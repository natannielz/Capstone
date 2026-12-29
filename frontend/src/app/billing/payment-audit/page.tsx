import type { Metadata } from 'next';
import { PaymentAuditWorkspace } from '../../../modules/billing/PaymentAuditWorkspace';
export const metadata: Metadata = { title: 'Riwayat keputusan pembayaran | Unit Toko', robots: { index: false, follow: false } };
export default function Page() { return <PaymentAuditWorkspace />; }
