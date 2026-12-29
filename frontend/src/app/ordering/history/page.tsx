import type { Metadata } from 'next';
import { BranchHistoryWorkspace } from '../../../modules/ordering/BranchHistoryWorkspace';

export const metadata: Metadata = { title: 'Riwayat cabang nonaktif | Unit Toko', robots: { index: false, follow: false } };
export default function Page() { return <BranchHistoryWorkspace />; }
