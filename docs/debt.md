# Utang teknis

- Halaman pemeriksaan pembayaran lambat saat beberapa panel memuat bersamaan: tiap baca mengunci baris sesi pembaca yang sama, jadi baca yang kalah diulang di server (`ActorRequiredFilter`, paling banyak 4 kali). Di mesin uji `verification/query` dan `original/query` sampai 8–9 detik. Perbaikan bila terasa di pemakaian nyata: satu baca gabungan untuk seluruh panel, bukan menambah percobaan.

- Halaman `/billing/payments` pembeli tetap menulis "Jumlah transfer ini belum dialokasikan" setelah pembayaran dialokasikan, karena baca draf/pengajuan pembayaran pembeli (`payment-client.ts`, state `draft|submitted`) tidak membawa info alokasi. Status lunas kini tampil di `/billing/invoices`. Perbaikan: sertakan status alokasi pada baca pengajuan pembeli, lalu ganti kalimat itu.

- Langkah 6 J05 baru terliput sebagian. Utang pemasok sudah diakui dan dipotong uang muka, tapi belum ada layanan pelunasan sisa utang pemasok lewat bank. `backend/src/UnitToko.Platform/Procurement/ProcurementSettlementService.PayableSource.cs` hanya punya `ProcurementPayableAdvanceSource`, jadi order kredit (tanpa uang muka) juga belum bisa dilunasi lewat bank.

- Setiap baca dan daftar invoice (`InvoiceQueries.BalancedAsync`) kini memutar ulang riwayat alokasi invoice itu untuk menghitung status bayar. Halaman 25 invoice dengan banyak alokasi akan lebih lambat (belum diukur). Perbaikan bila terasa lambat: baca saldo dari head `paymentInvoiceBalances` yang sudah tersegel tanpa replay penuh, atau beri batas halaman lebih kecil.

- `PaymentSupplementReviewPanel.tsx` masih menampilkan waktu lampiran mentah (`attachedAt`), karena `frontend/tests/payment-pdf-supplement.test.ts` mengunci daftar impor panel itu. Perbaiki dengan `formatDateTime` begitu tes itu boleh mengizinkan `@/lib/format`.
- `/ordering/history`: satu pesanan yang isinya tidak cocok dengan sidik jarinya menutup seluruh halaman itu, jadi pesanan yang lebih lama di cabang yang sama ikut tidak terbuka. Aman (tidak ada yang bocor), tapi bila terjadi pada data nyata, tampilkan baris itu sebagai rusak dan lanjutkan.
- `FirstAdminBootstrap.cs`: entri audit `identity.bootstrap.authority` tidak mencatat daftar izin dan izin delegasi akun bantu. Bukan celah keamanan; lengkapi bila riwayat akses perlu diaudit penuh.
- Laporan umur piutang dan utang (`AgingReportEndpoints.cs`) belum punya catatan baca (read audit) sendiri. Tambahkan bila auditor perlu tahu siapa membuka laporan itu.
- Jejak audit pembayaran belum memuat keputusan pelunasan pengadaan, pencairan dana, dan rekening bank pemasok. Gabungkan bila auditor butuh satu tampilan untuk semua keputusan uang.
