# Kesehatan sistem

Halaman `/operations/health` menunjukkan apakah layanan pendukung bisa dipakai, apakah pekerjaan latar berjalan, apakah basis data siap, dan apakah pembersihan draf mengikuti jadwal. Akses memerlukan `technical.configure` pada cakupan administratif. Halaman tersedia pada rilis pilot dan rilis penuh, karena rilis pertama juga perlu diawasi.

Laporan hanya berisi jumlah, umur, keadaan, dan waktu pemeriksaan. Tidak ada nama, nominal, nomor dokumen, atau isi pekerjaan yang keluar dari basis data melalui laporan ini (Q10, [checklist utama](../quality/production-progress.md)). API: `POST /api/v1/operations/health/query` dengan `{"purpose": "operator-health"}`; balasan `Cache-Control: private, no-store`.

## Membaca laporan

Bagian atas memberi satu keadaan: **Semua pemeriksaan normal**, **Ada yang perlu diperhatikan**, atau **Perlu tindakan sekarang**. Keadaan mengikuti temuan terburuk. Halaman membaca ulang setiap menit selama tab terlihat; **Periksa ulang** membaca seketika.

| Temuan | Arti | Batas |
| --- | --- | --- |
| Pekerjaan gagal | Item outbox berstatus `dead`; tidak akan dicoba lagi otomatis. | Tindakan bila lebih dari 0 |
| Sedang dicoba ulang | Item berstatus `retry`; sistem masih mencoba. | Perhatian bila lebih dari 0 |
| Pekerjaan tertua menunggu | Umur item `pending`, `retry`, atau `leased` tertua. Item gagal dihitung, tidak diberi umur. | Perhatian ≥ 10 menit, tindakan ≥ 60 menit |
| Draf terlambat dibersihkan | Draf yang dibuang dan masa pemulihannya berakhir lebih dari sehari lalu, tetapi belum dihapus. | Perhatian bila lebih dari 0 |
| Versi skema | Migrasi terakhir yang diterapkan dibanding versi yang dibutuhkan aplikasi. | Tindakan bila berbeda |
| Basis data | Node yang dipakai API menerima penulisan (`isWritablePrimary`). | Tindakan bila tidak |
| Replikasi | Selisih waktu oplog replika terhadap node utama. Kosong bila akun basis data tidak boleh membaca `replSetGetStatus`. | Perhatian ≥ 10 detik, tindakan ≥ 60 detik |

## Layanan pendukung

Tabel **Layanan pendukung** memeriksa setiap layanan yang dipakai API setiap kali laporan dibaca. Setiap baris berisi keadaan (**Berjalan**, **Gagal**, **Belum diatur**, atau **Tidak diketahui**), waktu pemeriksaan, dan satu kalimat tentang yang perlu dilakukan. Setiap pemeriksaan hanya membaca, dibatasi 3 detik, dan berjalan terpisah: pemeriksaan yang macet atau gagal terbaca **Gagal** tanpa menahan halaman atau menyembunyikan baris lain. Alasan kegagalan (jalur folder, host, port, id kunci, isi galat) tidak pernah dikirim ke halaman; cari alasannya di log host.

| Layanan | Cara memeriksa | Belum diatur bila |
| --- | --- | --- |
| Penyedia masuk | Satu GET dokumen discovery penyedia lewat back channel penangan masuk API. | `Identity:Auth0:Enabled` bukan `true` |
| Kunci sesi | Enkripsi lalu dekripsi di memori dengan kunci sesi terlindungi. | Masuk akun tidak aktif |
| Segel bukti | Cincin kunci segel termuat saat API mulai. **Gagal** bila `Integrity:SealsRequired` aktif tetapi kunci tidak ada. | Tidak ada kunci dan segel tidak diwajibkan |
| Penyimpanan foto dan dokumen | Aktivasi penyimpanan yang sama dengan unggahan: folder, rantai induk, NTFS, dan ACL. Tidak ada berkas yang dibuat. | Bagian `Evidence:PrivateWindows` kosong |
| Penyimpanan video | Sama, untuk `Evidence:PrivateVideoWindows`. | Bagian itu kosong |
| Pemindai virus | Perintah `VERSION` ke clamd lokal dengan pemeriksaan versi mesin, versi definisi, dan umur definisi yang sama dengan pemindaian. Tidak ada isi yang dikirim. | Tidak ada bagian `Scanner` di `Evidence:Validation`, `Evidence:ImageRevalidation`, `Evidence:VideoValidation`, atau `Evidence:PdfValidation` pada konfigurasi API |
| Mesin OCR | Daftar berkas runtime OCR lengkap dan setiap berkas yang dipin ada. Hash tetap diperiksa oleh setiap pekerjaan OCR, tidak oleh halaman ini. | Tidak ada bagian `Engine` di `Evidence:PaymentOcr` atau `Evidence:SupplierDocumentOcr` pada konfigurasi API |
| Proses worker | Sewa (lease) pada outbox. Lihat di bawah. | Tidak dipakai |

**Belum diatur tidak pernah berarti normal**: keadaan ini muncul sebagai temuan **Perhatian**. Pemindai virus dan mesin OCR dipakai oleh worker. Agar halaman ini bisa memeriksanya, salin bagian `Scanner` dan `Engine` yang sama dari konfigurasi worker ke konfigurasi API; API tidak memakai bagian itu untuk hal lain.

**Proses worker** tidak mengirim sinyal hidup, dan laporan ini tidak menambah koleksi baru untuk itu. Keadaan dibaca dari sewa outbox: **Berjalan** bila ada pekerjaan yang sedang disewa dengan masa sewa yang masih berlaku; **Gagal** bila ada sewa yang habis lebih dari 5 menit lalu dan tidak diambil ulang (worker yang memegangnya berhenti); selain itu **Tidak diketahui**, yaitu worker sedang menganggur atau tidak berjalan. Keadaan ini menjadi **Catatan**, bukan normal. Untuk memastikan, periksa layanan Windows `UnitToko.Worker` di host. Antrean yang menunggu lama (di bawah) adalah tanda tidak langsung bahwa worker berhenti.

Halaman dari versi frontend yang lebih baru tetap bisa membaca API lama yang belum melaporkan layanan pendukung; halaman lalu menulis catatan bahwa server belum melaporkannya.

## Antrean dan basis data

**Antrean latar** memisahkan OCR dokumen (jenis yang berakhir `.ocr.requested`: bukti pembayaran dan dokumen pemasok) dari pekerjaan latar lain (notifikasi dan integrasi).

**Pembersihan draf terakhir** adalah waktu draf terakhir benar-benar dihapus. Audit hanya ditulis saat ada draf yang dihapus, jadi waktu lama tanpa draf terlambat bukan masalah.

## Menanggapi temuan

1. **Pekerjaan gagal.** Periksa log worker (`UnitToko.Worker`) untuk jenis pekerjaan yang gagal. Untuk OCR, pastikan layanan dokumen berjalan ([document-processing](document-processing.md)). Jangan mengubah status item langsung di basis data; perbaiki penyebab, lalu ikuti prosedur pemrosesan ulang modul terkait.
2. **Antrean menumpuk atau menunggu lama.** Pastikan proses worker hidup dan tidak berhenti karena migrasi (`Migrate` hanya untuk proses migrasi). Periksa beban CPU dan koneksi Mongo.
3. **Draf terlambat dibersihkan.** Pastikan `Retention:OrderDraftPurge:Enabled` tidak bernilai `false` pada worker. Penolakan karena ketidakcocokan audit disimpan untuk diperiksa dan tidak pernah dihapus lebih awal; laporkan ke penanggung jawab integritas.
4. **Versi skema berbeda.** Jalankan worker dalam mode migrasi sebelum membuka layanan. Bila basis data lebih baru dari aplikasi, aplikasi yang terpasang lebih lama dari migrasi; pasang versi yang sesuai.
5. **Basis data tidak menerima penulisan atau replika tertinggal.** Periksa status replica set dan node utama. Penulisan akan ditolak sampai node utama tersedia.
6. **Layanan pendukung Gagal atau Belum diatur.** Ikuti kalimat pada baris itu. Untuk penyimpanan bukti lihat [private-evidence-storage](private-evidence-storage.md); untuk pemindai dan OCR lihat [document-processing](document-processing.md); untuk segel jalankan `UnitToko.Api provision-seal-keys` dengan konfigurasi lingkungan itu. Setelah memperbaiki, tekan **Periksa ulang**.

## Bukti pemeriksaan lokal

Backend: `OperatorHealthTests` (jumlah, umur, draf terlambat, tanpa isi bisnis; izin `technical.configure`; setiap layanan pendukung terbaca dalam batas waktu tanpa alasan; sinyal worker), `OperatorHealthBrowserTests` (halaman melalui API nyata dengan campuran Berjalan, Gagal, Belum diatur, dan Tidak diketahui; penolakan akun tanpa izin), `ReleaseProfileTests.Pilot_maps_the_operator_health_report`, dan return path pada `Auth0ClaimsTests`. Frontend: `tests/operator-health.test.ts` (parser ketat, temuan dan batas, tampilan tabel dan lencana, navigasi akun) dan `tests/release-scope.test.ts`.
