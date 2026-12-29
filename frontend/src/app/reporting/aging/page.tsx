import type {Metadata} from 'next';
import {AgingReportWorkspace} from '../../../modules/reporting/AgingReportWorkspace';

export const metadata: Metadata = {
  title: 'Umur piutang dan utang | Unit Toko',
  description: 'Laporan baca saja umur piutang, utang pemasok, dan penerimaan siap ditagih dari saldo tersimpan pada cakupan Anda.',
  robots: {index: false, follow: false},
};

export default function AgingReportsPage() {return <AgingReportWorkspace />;}
