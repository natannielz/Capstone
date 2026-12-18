import type { components } from "../../api/generated/schema";
import { RequestNotSentError } from "../../api/client";
import { isPilotPathAllowed, isPilotRelease } from '../../lib/release-scope';
import { isReturnQuery } from './return-query';

export type IdentitySession = components["schemas"]["IdentitySessionDto"];

export class IdentityFailure extends Error {
  constructor(readonly status: number, readonly code: string, readonly traceId?: string) {
    super(code); this.name = "IdentityFailure";
  }
}

/** Where sign-in leads when no page asked for a destination: the staff home, which sends a buyer on to the store (G-020). */
export const HOME_PATH = "/workspace";
// Pages that are not workspace destinations but are still places to come back to after signing in.
const pageReturnPaths = ["/", HOME_PATH, "/identity/account", "/katalog", "/shop", "/cart", "/ordering/checkout"];
/**
 * Every exact page a sign-in may return to: the pages above plus every navigation destination (so a new destination is
 * returnable the day it is listed). The API keeps the same list in Auth0Options.AllowedReturnPaths;
 * tests/return-paths-parity.test.ts fails when the two differ.
 */
export function identityReturnPaths(): string[] { return [...new Set([...pageReturnPaths, ...destinationHrefs()])]; }
// A product page returns by its canonical public UUID only; the server checks the same pattern.
const productReturnPath = (value: string) => /^\/shop\/[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$(?![\s\S])/.test(value);
export { isReturnQuery };
export function isAllowedReturnPath(value: string): boolean {
  if (value.length > 200) return false;
  const mark = value.indexOf("?"), path = mark < 0 ? value : value.slice(0, mark);
  if (mark >= 0 && !isReturnQuery(value.slice(mark + 1))) return false;
  return (identityReturnPaths().includes(path) || productReturnPath(path)) && (!isPilotRelease || isPilotPathAllowed(path));
}
const allowedReturnPath = isAllowedReturnPath;
export const identityReturnPath = (value?: string | null, fallback = HOME_PATH) => value && allowedReturnPath(value) ? value : fallback;
/** The sign-in page's destination, and whether a page asked for it (an already signed-in visitor then continues there). */
export function loginContinuation(search: string): { returnPath: string; requested: boolean } {
  const requested = new URLSearchParams(search).get("returnPath");
  return requested && allowedReturnPath(requested) ? { returnPath: requested, requested: true } : { returnPath: HOME_PATH, requested: false };
}
const validId = (value: string) => /^[1-9][0-9]{0,18}$/.test(value) && (value.length < 19 || value <= "9223372036854775807");
const validTime = (value: unknown): value is string => typeof value === "string" && value.length <= 40 && /^\d{4}-\d\d-\d\dT/.test(value) && Number.isFinite(Date.parse(value));
const record = (value: unknown): value is Record<string, unknown> => value !== null && typeof value === "object" && !Array.isArray(value);

/** This is a display contract, never a source of authorization. Invalid responses clear the account view. */
export function parseIdentitySession(value: unknown): IdentitySession {
  const invalid = () => { throw new IdentityFailure(502, "invalid_session_response"); };
  if (!record(value) || typeof value.authenticated !== "boolean" || !validTime(value.serverTime) || !Array.isArray(value.stepUpOperations) || value.stepUpOperations.length > 200 ||
    !value.stepUpOperations.every(item => typeof item === "string" && /^[a-z]+(?:\.[a-z]+){1,4}$/.test(item))) return invalid();
  const timeFields = ["factorCompletedAt", "freshFactorUntil", "idleExpiresAt", "absoluteExpiresAt"] as const;
  if (!value.authenticated) {
    if (value.account !== null || timeFields.some(field => value[field] !== null) || value.stepUpOperations.length !== 0) return invalid();
  } else {
    if (!record(value.account) || typeof value.account.userId !== "string" || !validId(value.account.userId) ||
      !(value.account.displayName === null || typeof value.account.displayName === "string" && value.account.displayName.length <= 200) ||
      typeof value.account.verifiedEmail !== "string" || value.account.verifiedEmail.length < 3 || value.account.verifiedEmail.length > 320 ||
      timeFields.some(field => !validTime(value[field]))) return invalid();
    if (Date.parse(value.idleExpiresAt as string) > Date.parse(value.absoluteExpiresAt as string) ||
      Date.parse(value.factorCompletedAt as string) > Date.parse(value.freshFactorUntil as string)) return invalid();
  }
  // Pick only display fields; unexpected provider or session secrets are never retained in UI state.
  return { authenticated: value.authenticated, account: value.account === null ? null : {
    userId: (value.account as Record<string, string>).userId,
    displayName: (value.account as Record<string, string | null>).displayName,
    verifiedEmail: (value.account as Record<string, string>).verifiedEmail,
  }, factorCompletedAt: value.factorCompletedAt as string | null, freshFactorUntil: value.freshFactorUntil as string | null,
    idleExpiresAt: value.idleExpiresAt as string | null, absoluteExpiresAt: value.absoluteExpiresAt as string | null,
    serverTime: value.serverTime, stepUpOperations: [...value.stepUpOperations] as string[] };
}

export function loginFields(returnPath: string, invitationId: string, invitationSecret: string, invitationRequired = false): Record<string, string> {
  if (!allowedReturnPath(returnPath)) throw new IdentityFailure(400, "invalid_return_path");
  if (!invitationRequired && !invitationId && !invitationSecret) return { returnPath };
  if (!validId(invitationId) || !/^[a-f0-9]{64}$/.test(invitationSecret)) throw new IdentityFailure(400, "invalid_invitation");
  return { returnPath, invitationId, invitationSecret };
}

export function stepUpFields(session: IdentitySession, operation: string, returnPath: string): Record<string, string> {
  if (!session.authenticated || !session.account) throw new IdentityFailure(401, "unauthenticated");
  if (!session.stepUpOperations.includes(operation)) throw new IdentityFailure(403, "step_up_not_allowed");
  if (!allowedReturnPath(returnPath)) throw new IdentityFailure(400, "invalid_return_path");
  return { expectedActorId: session.account.userId, operation, returnPath };
}

/** Server clock estimate: serverTime plus the time elapsed since the session was observed. */
export const sessionNow = (session: IdentitySession, elapsedMs: number) => Date.parse(session.serverTime) + Math.max(0, elapsedMs);

export function sessionTiming(session: IdentitySession, elapsedMs: number) {
  const now = sessionNow(session, elapsedMs);
  const expired = !session.authenticated || session.idleExpiresAt === null || session.absoluteExpiresAt === null ||
    now >= Math.min(Date.parse(session.idleExpiresAt), Date.parse(session.absoluteExpiresAt));
  return { expired, fresh: !expired && session.freshFactorUntil !== null && now < Date.parse(session.freshFactorUntil) };
}

export function canManageAccounts(actions: readonly string[]) { return actions.some(action => ["invite.manage", "recovery.initiate", "membership.approve", "access.approve", "access.audit.read"].includes(action)); }

export function canReviewPeople(actions: readonly string[]) { return actions.some(action => ["person.review.read", "person.review.propose", "person.review.approve"].includes(action)); }

export function canUseOrganizationAddresses(actions: readonly string[]) { return actions.some(action => ["organization.address.read", "technical.configure", "organization.approve"].includes(action)); }

export function canUseStockSources(actions: readonly string[]) { return actions.some(action => ["stock.source.read", "stock.source.propose", "stock.source.approve"].includes(action)); }

export function canUseStockSourcePolicies(actions: readonly string[]) { return actions.some(action => ["stock.source.read", "stock.source.policy.propose", "stock.source.policy.approve"].includes(action)); }

export function canUseStockSourceSuspensions(actions: readonly string[]) { return actions.includes("stock.source.read") || actions.includes("stock.source.suspend"); }

export function canReadAccessHistory(actions: readonly string[]) { return actions.some(action => ["access.audit.read", "access.approve", "membership.approve", "access.revoke", "technical.configure", "organization.approve"].includes(action)); }

export function canUseStockCounts(actions: readonly string[]) { return actions.includes("stock.count") || actions.includes("stock.read"); }

export function canUseStockSourceReconciliations(actions: readonly string[]) { return ["read", "propose", "decide"].some(action => actions.includes("stock.source.reconciliation." + action)); }

/**
 * Who a destination serves (R2: buyer tasks from the storefront, staff tasks in the workspace):
 * - `store`: a storefront page; the workspace reaches it only through the one store door;
 * - `buyer` lists the actions with which the page is a buyer's task (shown in the storefront account menu);
 * - `staff` lists the actions with which a shared page is back-office work. A page with neither is staff-only.
 * A person is staff when their grants open a page as back-office work, never because a permission is missing from a buyer list.
 */
type Destination = { href: string; label: string; description: string; visible: boolean; store?: true; buyer?: readonly string[]; staff?: readonly string[] };
const DELEGATIONS = "/administration/delegations";
function destinationEntries(actions: readonly string[]): Destination[] {
  const entries: Destination[] = [
    { href: DELEGATIONS, label: "Delegasi sementara", description: "Ikuti izin sementara dan catatan serah-terima yang melibatkan akun Anda.", visible: false, buyer: [] },
    { href: '/ordering/requests', label: 'Permintaan saya', description: 'Susun kebutuhan cabang dan ikuti hasil peninjauan toko.', visible: actions.some(action => ['order.request.read', 'order.request.submit'].includes(action)), store: true },
    { href: '/ordering/requests/incoming', label: 'Permintaan masuk', description: 'Periksa kemasan dan catatan permintaan, lalu berikan keputusan toko.', visible: actions.includes('order.request.decide') },
    { href: "/inventory/source-reconciliations", label: "Rekonsiliasi jumlah fisik", description: actions.includes("stock.source.reconciliation.read") ? "Bandingkan pengamatan lengkap dengan catatan sumber stok dan pemeriksaan orang berbeda." : "Periksa hasil permintaan rekonsiliasi milik Anda yang belum terkonfirmasi.", visible: canUseStockSourceReconciliations(actions) },
    { href: "/fulfillment/cases", label: "Keluhan barang", description: "Laporkan masalah pada barang yang diterima dan ikuti pengajuannya.", visible: actions.some(action => ["case.read", "case.request"].includes(action)), buyer: ["case.read", "case.request"], staff: ["case.manage"] },
    { href: "/fulfillment/preparations", label: "Persiapan kiriman", description: "Pilih kemasan dan jumlah yang akan disiapkan dari pesanan toko yang diterima.", visible: actions.includes("shipment.prepare") },
    { href: "/fulfillment/dispatches", label: "Keberangkatan kiriman", description: "Periksa lot fisik dan kurir sebelum barang diberangkatkan.", visible: actions.includes("shipment.dispatch") },
    { href: "/fulfillment/shipments", label: "Kiriman", description: "Lihat barang yang diberangkatkan dan tujuan dalam penugasan Anda.", visible: actions.some(action => ["shipment.read", "delivery.attempt"].includes(action)), buyer: ["shipment.read"], staff: ["delivery.attempt"] },
    { href: "/fulfillment/courier-assignments", label: "Penugasan kurir", description: "Tinjau kurir yang bertugas dan serahkan tugas pengiriman.", visible: actions.includes("shipment.assign") },
    { href: "/fulfillment/receive", label: "Penerimaan kiriman", description: "Pindai QR kurir atau periksa hasil konfirmasi penerimaan.", visible: actions.includes("receipt.accept"), buyer: ["receipt.accept"] },
    { href: "/billing/invoices", label: "Tagihan", description: "Tinjau penerimaan, terbitkan invoice dan periksa dokumen tagihan.", visible: actions.some(action => ["invoice.read", "invoice.issue"].includes(action)), buyer: ["invoice.read"], staff: ["invoice.issue"] },
    { href: "/billing/invoice-releases", label: "Persetujuan penerbitan tagihan", description: "Usulkan dan periksa sumber, biaya, format, serta pembukuan sebelum invoice diterbitkan.", visible: actions.includes("invoice.read") && actions.includes("invoice.release.read") },
    { href: "/billing/bank-receipts", label: "Penerimaan bank", description: "Periksa kredit independen dan telusuri pencatatan kas.", visible: actions.includes("bank.receipt.read") },
    { href: "/billing/bank-statements", label: "Mutasi bank", description: "Periksa dan simpan sumber mutasi untuk rekonsiliasi independen.", visible: actions.includes("bank.statement.read") },
    { href: "/billing/payment-audit", label: "Riwayat keputusan pembayaran", description: "Lihat siapa menyetujui mutasi bank, rekening penerimaan, dana masuk dan pembayaran.", visible: ["bank.statement.read", "bank.receipt.read", "receiving.account.read", "payment.review.read"].some(action => actions.includes(action)) },
    { href: "/billing/receiving-accounts", label: "Rekening penerimaan", description: "Ajukan dan periksa rekening melalui kanal bank yang disetujui.", visible: actions.includes("receiving.account.read") },
    { href: "/procurement/suppliers", label: "Pemasok dan kode sumber", description: "Ajukan identitas pemasok, periksa kanal tepercaya dan tinjau pemetaan barang.", visible: actions.some(action => ["supplier.change.propose", "supplier.change.approve"].includes(action)) },
    { href: "/procurement/supplier-banks", label: "Rekening pemasok", description: "Tinjau rekening pemasok dan pemeriksaan melalui kanal bank yang disetujui.", visible: actions.includes("supplier.bank.read") },
    { href: "/procurement/disbursements", label: "Bukti uang muka pemasok", description: "Simpan rincian dan bukti asli uang muka untuk pemeriksaan bank independen.", visible: actions.includes("procurement.disbursement.read") },
    { href: "/procurement/quality-acceptances", label: "Penerimaan mutu barang", description: "Tinjau bagian barang yang diterima mutunya secara independen. Seluruh barang tetap ditahan.", visible: ["read", "propose", "decide"].some(action => actions.includes("procurement.qualityacceptance." + action)) },
    { href: "/procurement/advance-returns", label: "Pengembalian uang muka", description: "Tinjau kredit bank dari pemasok, pembagian ke uang muka pesanan yang sama dan hasil pembukuan.", visible: ["read", "propose", "decide"].some(action => actions.includes("procurement.advancereturn." + action)) },
    { href: "/procurement/supplier-payables", label: "Utang pemasok", description: actions.includes("procurement.payable.read") ? "Tinjau pengakuan utang, penerapan uang muka terverifikasi dan sisa yang tercatat." : "Periksa hasil permintaan utang pemasok milik Anda yang belum terkonfirmasi.", visible: ["read", "propose", "decide"].some(action => actions.includes("procurement.payable." + action)) },
    { href: "/procurement/stock-valuations", label: "Penilaian stok ditahan", description: "Tinjau biaya dari invoice yang dicocokkan dan putuskan jurnal penilaian; barang tetap ditahan.", visible: ["procurement.stockvaluation.read", "procurement.read", "stock.read"].every(permission => actions.includes(permission)) },
    { href: "/procurement/stock-receipts", label: "Penerimaan stok ditahan", description: "Catat kemasan dari pemeriksaan ke stok ditahan; penilaian dan pelepasan masih diperlukan.", visible: actions.includes("procurement.read") && actions.includes("stock.read") },
    { href: "/procurement/supplier-claims", label: "Klaim pemasok", description: "Ajukan barang bermasalah atau kekurangan dan tinjau keputusan internal.", visible: actions.includes("procurement.read") },
    { href: "/procurement/supplier-documents", label: "Dokumen pemasok dan pencocokan", description: "Tinjau invoice atau SPH, gambar asli dan pencocokan dengan sumber pengadaan.", visible: actions.includes("procurement.read") },
    { href: "/procurement/inspections", label: "Pemeriksaan barang pengadaan", description: "Periksa kemasan dan kondisi barang dengan video asli; hasil tetap dalam karantina.", visible: actions.includes("procurement.read") },
    { href: "/procurement/receiving", label: "Penerimaan pengadaan", description: "Catat pemberitahuan pemasok dan koli yang diterima sebelum pemeriksaan barang.", visible: actions.includes("procurement.read") },
    { href: "/procurement/settlements", label: "Verifikasi debit pemasok", description: "Cocokkan bukti uang muka dengan debit bank secara independen dan periksa jurnalnya.", visible: actions.includes("procurement.settlement.read") && actions.includes("procurement.disbursement.read") },
    { href: "/procurement/funding", label: "Otorisasi uang muka", description: "Ajukan dan tinjau nominal uang muka pesanan sesuai kebijakan keuangan.", visible: actions.some(action => ["funding.read", "funding.request", "funding.approve"].includes(action)) },
    { href: "/procurement/purchase-orders", label: "Pesanan pembelian", description: "Tinjau pemasok, kemasan, nilai pembelian dan syarat pembayaran dari permintaan yang disetujui.", visible: actions.some(action => ["procurement.read", "procurement.prepare", "procurement.approve"].includes(action)) },
    { href: "/procurement/requests", label: "Permintaan pengadaan", description: "Ajukan dan periksa kebutuhan barang berdasarkan lokasi, jalur dan kemasan katalog.", visible: actions.some(action => ["procurement.read", "procurement.prepare", "procurement.approve"].includes(action)) },
    { href: "/accounting/books", label: "Buku akuntansi", description: "Tinjau pemetaan akun dan periode pertama buku organisasi, toko dan kanal.", visible: actions.some(action => ["accounting.book.read", "accounting.book.propose", "accounting.book.approve"].includes(action)) },
    { href: "/reporting/accounts", label: "Laporan akun dan jurnal", description: "Lihat saldo kumulatif dan unduh jurnal dari buku toko yang diizinkan.", visible: actions.includes("report.read") },
    { href: "/reporting/aging", label: "Umur piutang dan utang", description: "Lihat umur piutang, utang pemasok dan penerimaan siap ditagih dari saldo tersimpan.", // invoice.read alone is a buyer reading its own invoices; the aging desk is for staff who also read releases or payables.
      visible: (actions.includes("invoice.read") && actions.includes("invoice.release.read")) || (actions.includes("procurement.payable.read") && actions.includes("procurement.read")) },
    { href: "/operations/anomalies", label: "Tinjauan operasional", description: "Periksa tanda dan catat tindak lanjut pada sumber toko yang diizinkan.", visible: actions.includes("operations.anomaly.read") },
    { href: "/billing/payment-reviews", label: "Pemeriksaan pembayaran", description: "Periksa pengajuan cabang, bukti asli dan saran pembacaan dalam cakupan akses.", visible: actions.includes("payment.review.read") && actions.includes("invoice.read") },
    { href: "/billing/payments", label: "Bukti pembayaran", description: "Catat transfer dan simpan bukti pembayaran untuk invoice cabang.", visible: actions.includes("payment.evidence") && actions.includes("invoice.read"), buyer: ["payment.evidence"] },
    { href: "/ordering/drafts", label: "Draf pesanan", description: "Lanjutkan kebutuhan barang dan rencana pengiriman cabang Anda.", visible: actions.includes("order.submit"), store: true },
    { href: "/ordering/orders", label: "Pesanan saya", description: "Lihat kemasan, tujuan, biaya dan perkembangan pesanan yang telah diajukan.", visible: actions.includes("order.read"), store: true },
    { href: '/ordering/history', label: 'Riwayat cabang nonaktif', description: 'Baca pesanan lama cabang yang aksesnya disetujui untuk Anda.', visible: actions.includes('history.read'), buyer: ['history.read'] },
    { href: '/ordering/substitutions', label: 'Penggantian barang', description: 'Ajukan kemasan pengganti atau tinjau perubahan jumlah dan harga sebelum menyetujuinya.', visible: actions.some(action => ['substitution.propose', 'substitution.accept'].includes(action)), buyer: ['substitution.accept'], staff: ['substitution.propose'] },
    { href: "/ordering/reviews", label: "Peninjauan pesanan", description: "Tinjau persetujuan belanja cabang atau penerimaan toko sesuai penugasan.", visible: actions.some(action => ["order.spend.approve", "order.accept", "order.cancel"].includes(action)), buyer: ["order.spend.approve", "order.cancel"], staff: ["order.accept"] },
    { href: "/ordering/spending-policies", label: "Aturan persetujuan belanja", description: "Ajukan dan periksa aturan persetujuan untuk cabang atau divisi.", visible: actions.some(action => ["order.spending.policy.read", "order.spending.policy.propose", "order.spending.policy.approve"].includes(action)), buyer: ["order.spending.policy.read"], staff: ["order.spending.policy.propose", "order.spending.policy.approve"] },
    { href: "/ordering/commercial-policies", label: "Aturan komersial", description: "Biaya, pajak, kewajiban dan syarat tagihan per cabang dan kanal toko.", visible: actions.some(action => ["order.commercial.policy.read", "order.commercial.policy.propose", "order.commercial.policy.approve"].includes(action)) },
    { href: "/shop", label: "Katalog kemasan", description: isPilotRelease ? "Periksa pilihan dan isi kemasan untuk kebutuhan organisasi Anda." : "Lihat isi dan harga kemasan dalam katalog akun Anda.", visible: actions.includes("catalog.read"), store: true },
    { href: "/catalog/prices", label: "Harga kemasan", description: "Ajukan harga per kemasan dan tinjau secara independen.", visible: actions.some(action => ["pricing.manage", "pricing.approve"].includes(action)) },
    { href: "/catalog/public", label: "Contoh katalog untuk tamu", description: "Pilih produk contoh yang boleh dilihat tamu tanpa harga, dengan persetujuan orang kedua.", visible: actions.some(action => ["catalog.public.propose", "catalog.public.approve"].includes(action)) },
    { href: "/inventory/sources/policies", label: "Kebijakan operasional stok", description: "Tetapkan pencatat stok dan prosedur pengoperasian melalui peninjauan.", visible: canUseStockSourcePolicies(actions) },
    { href: "/inventory/sources/suspensions", label: "Penghentian sumber", description: "Periksa kanal terdampak dan catat penghentian sesuai penugasan.", visible: canUseStockSourceSuspensions(actions) },
    { href: "/inventory/sources/aliases", label: "Pemetaan kanal", description: "Tinjau penggunaan satu alokasi oleh kanal lain.", visible: canUseStockSources(actions) },
    { href: "/inventory/sources/revisions", label: "Perubahan sumber", description: "Bandingkan dan tinjau perubahan alokasi yang sudah terdaftar.", visible: canUseStockSources(actions) },
    { href: "/inventory/sources", label: "Sumber stok", description: "Ajukan dan tinjau pengaturan sumber stok sesuai penugasan.", visible: canUseStockSources(actions) },
    { href: "/inventory/sources/activations", label: "Aktivasi sumber stok", description: "Periksa serah terima sumber kosong dengan persetujuan orang berbeda. Aktivasi tidak menambahkan barang.", visible: canUseStockSources(actions) },
    { href: "/inventory/counts", label: "Hitung barang", description: "Catat hitungan fisik atau lihat pengamatan sesuai penugasan.", visible: canUseStockCounts(actions) },
    { href: "/inventory/replenishment", label: "Kebutuhan pembelian", description: "Tinjau stok, pesanan dan jadwal pasokan untuk menghitung kebutuhan selama waktu tunggu.", visible: actions.includes("stock.read") },
    { href: "/inventory/stock-releases", label: "Pelepasan stok ditahan", description: "Periksa barang yang sudah diterima, disetujui mutunya, dan dinilai sebelum menjadi stok tersedia.", visible: actions.some(action => ["stock.release.propose", "stock.release.approve"].includes(action)) },
    { href: "/inventory/pack-conversions", label: "Aturan buka kemasan", description: "Ajukan dan periksa aturan kemasan. Persetujuan aturan belum memindahkan stok.", visible: actions.includes("stock.convert") },
    { href: "/inventory/pack-conversion-executions", label: "Pelaksanaan buka kemasan", description: "Pratinjau dan catat konversi lot yang tersedia beserta jumlah dan nilai barang.", visible: actions.includes("stock.convert") },
    { href: "/administration/catalog", label: "Katalog toko", description: "Kelola keluarga produk dan kemasan dalam lingkup toko Anda.", visible: actions.includes("catalog.manage") },
    { href: "/administration/person-reviews", label: "Keterkaitan akun", description: "Tinjau pengajuan penangguhan keterkaitan akun sesuai penugasan.", visible: canReviewPeople(actions) },
    { href: "/administration/accounts", label: "Akun dan undangan", description: "Tinjau undangan dan akun sesuai lingkup tugas.", visible: canManageAccounts(actions) },
    { href: "/administration/access", label: "Akses dan keanggotaan", description: "Ajukan atau tinjau izin sesuai cakupan tugas.", visible: actions.some(action => action.startsWith("access.") || action.startsWith("membership.")) },
    { href: "/administration/organizations/addresses", label: "Alamat organisasi", description: "Ajukan dan periksa alamat penagihan, cabang dan gudang sesuai penugasan.", visible: canUseOrganizationAddresses(actions), buyer: ["organization.address.read"], staff: ["technical.configure", "organization.approve"] },
    { href: "/administration/organizations", label: "Organisasi dan unit", description: "Kelola struktur organisasi melalui persetujuan.", visible: actions.some(action => ["technical.configure", "organization.approve", "access.audit.read"].includes(action)) },
    { href: "/operations/health", label: "Kesehatan sistem", description: "Periksa antrean latar, OCR, pembersihan draf, versi skema dan replikasi basis data.", visible: actions.includes("technical.configure") },
    { href: "/administration/history", label: "Riwayat perubahan", description: "Periksa jejak pengajuan dan keputusan akses.", visible: canReadAccessHistory(actions) },
  ];
  // Temporary delegation hands over back-office duties, so only staff see it (G-028).
  const staff = entries.some(entry => opensAsStaffWork(entry, actions));
  return entries.map(entry => entry.href === DELEGATIONS ? { ...entry, visible: staff } : entry);
}
const opensAsStaffWork = (entry: Destination, actions: readonly string[]) => entry.visible && !entry.store &&
  (entry.staff ? entry.staff.some(action => actions.includes(action)) : !entry.buyer);
const inRelease = (href: string) => !isPilotRelease || isPilotPathAllowed(href);

/** Workspace destinations the actor's grants open. Storefront pages are not listed: the workspace reaches them through `storeDoor`. */
export function identityDestinations(actions: readonly string[]) {
  return destinationEntries(actions).filter(item => item.visible && !item.store && inRelease(item.href));
}

/** Staff hold a grant that opens a page as back-office work. Display only: every API authorises independently. */
export function isStaffActor(actions: readonly string[]): boolean {
  return destinationEntries(actions).some(entry => opensAsStaffWork(entry, actions) && inRelease(entry.href));
}

/** One home per person (G-020): staff work from /workspace, buyers from the store, anyone else from their account. */
export function homeFor(actions: readonly string[]): string {
  return isStaffActor(actions) ? HOME_PATH : actions.includes("catalog.read") ? "/shop" : "/identity/account";
}

/** The one door from the workspace into the storefront: buying for a branch, or only looking at the catalog. */
export function storeDoor(actions: readonly string[]): { href: string; label: string; description: string } | null {
  if (!actions.includes("catalog.read")) return null;
  return actions.some(action => ["order.submit", "order.request.submit"].includes(action))
    ? { href: "/shop", label: "Belanja untuk cabang", description: "Buka toko untuk memilih kemasan, mengisi keranjang dan mengikuti pesanan cabang Anda." }
    : { href: "/shop", label: "Katalog kemasan", description: "Lihat isi kemasan dalam katalog akun Anda." };
}

/** A buyer's tasks outside the storefront pages (receipt, invoices, payments, complaints, shipments, spending approval), for the store account menu (G-018). */
export function buyerTasks(actions: readonly string[]): { href: string; label: string }[] {
  return destinationEntries(actions).filter(entry => entry.visible && entry.buyer?.some(action => actions.includes(action)) && inRelease(entry.href))
    .map(entry => ({ href: entry.href, label: entry.label }));
}

/** Every destination path, regardless of the actor's permissions (for marking the open page in navigation). */
export function destinationHrefs(): string[] {
  return destinationEntries([]).map(entry => entry.href);
}

/** A destination's own name regardless of the actor's permissions (e.g. the current page when access is unavailable). */
export function destinationLabel(href: string): string | undefined {
  return destinationEntries([]).find(entry => entry.href === href)?.label;
}

export function identityMessage(error: unknown): string {
  if (error instanceof RequestNotSentError) return "Permintaan belum dikirim. Perlindungan sesi belum dapat disiapkan. Periksa koneksi, lalu coba lagi.";
  if (!(error instanceof IdentityFailure)) return "Koneksi belum tersedia. Periksa koneksi, lalu coba lagi. Tidak ada perubahan akun yang dikirim.";
  if (error.code === "invalid_invitation") return "Masukkan nomor dan kode undangan lengkap dari pengelola. Gunakan alamat email yang menerima undangan.";
  if (error.code === "actor_changed") return "Akun di peramban telah berubah. Muat ulang sebelum melanjutkan.";
  if (error.status === 401) return "Sesi Anda perlu diperbarui. Masuk kembali untuk melanjutkan.";
  if (error.status === 403) return "Akun atau tindakan ini belum memiliki akses yang disetujui. Hubungi pengelola organisasi Anda.";
  if (error.status === 429) return "Terlalu banyak percobaan. Tunggu sebentar sebelum mencoba kembali.";
  if (error.status >= 500) return "Layanan akun belum tersedia. Coba lagi nanti atau hubungi pengelola organisasi Anda.";
  return "Permintaan belum dapat dilanjutkan. Periksa isian dan status akun Anda.";
}

/** Pages that are a buyer's own task for some grant (invoices, payments, receipt, complaints, shipments, approvals, substitutions…). */
export function buyerTaskHrefs(): string[] {
  return destinationEntries([]).filter(entry => !entry.store && (entry.buyer?.length ?? 0) > 0).map(entry => entry.href);
}

/** Where "Lanjutkan" on the sign-in page leads someone already signed in: the page that asked, else their own home (G-044). */
export function signedInContinuation(search: string, actions: readonly string[]): string {
  const continuation = loginContinuation(search);
  return continuation.requested ? continuation.returnPath : homeFor(actions);
}
