# Pemulihan cadangan dan latihan pemulihan

Pemulihan diterima hanya jika setiap koleksi (dokumen, validator, indeks), setiap objek bukti dan setiap file kunci sama persis dengan keadaan sebelum pencadangan. Pemulihan yang "berhasil" tetapi kehilangan satu dokumen, satu indeks unik, satu file bukti atau satu file kunci ditolak (Q09, J15, [checklist utama](../quality/production-progress.md)).

Alat: `backend/tools/UnitToko.RestoreDrill` (verifikasi di `UnitToko.Platform/Operations/RestoreVerification.cs`). Manifest (format 2) hanya berisi jumlah, nama file dan hash SHA-256; tidak ada isi dokumen, byte file atau materi kunci. Manifest format 1 (tanpa kunci) ditolak.

## Satu set cadangan

Basis data, penyimpanan bukti dan direktori kunci dicadangkan dan dipulihkan bersama, dari titik waktu yang sama. Tanpa direktori kunci, sistem yang dipulihkan tidak bisa membaca data yang dilindunginya:

| Bagian | Konfigurasi | Isi | Tanpa bagian ini |
| --- | --- | --- | --- |
| Basis data | `Mongo:Uri`, `Mongo:Database` | Semua koleksi | Tidak ada data |
| Bukti privat | `Evidence:PrivateWindows:Root`; video di `Evidence:PrivateVideoWindows:Root` | Foto, PDF, video asli | Bukti hilang |
| Direktori kunci | `Identity:Keys:Directory` | Cincin kunci Data Protection (sesi, OIDC, anti-forgery, payload identitas terlindung) dan cincin kunci segel (`seal-current.txt`, `seal-key-*.protected`) | Sesi, undangan, pemulihan akun dan segel riwayat stok/faktur tidak terbaca |
| Folder sertifikat | folder dari `Identity:Keys:CertificatePath` dan `PreviousCertificates` | File PKCS#12 yang mendekripsi cincin kunci | Cincin kunci tidak bisa dibuka |

Kata sandi sertifikat (`Identity:Keys:CertificatePassword`) bukan bagian dari cadangan file; simpan di penyimpanan rahasia operator dan pulihkan dari sana. Bukti tidak dienkripsi dengan kunci aplikasi; keutuhannya dibuktikan lewat hash manifest.

## Pemulihan nyata

Cara pencadangan tidak memengaruhi verifikasi: salinan file setelah `mongod` berhenti bersih, `mongodump`/`mongorestore`, atau snapshot layanan terkelola.

1. **Sebelum mencadangkan**, hentikan penulisan (API dan worker), lalu tangkap manifest:

   ```powershell
   dotnet UnitToko.RestoreDrill.dll capture --mongo-uri "<uri>" --database <nama> --evidence-root <folder bukti> --key-directories "<folder kunci>;<folder sertifikat>" --out manifest.json
   ```

   Simpan `manifest.json` bersama cadangan, terpisah dari server yang dicadangkan.
   `--key-directories` wajib. Nama folder terakhir tiap direktori harus berbeda, karena salinan pulihan dicocokkan lewat nama itu. Capture menolak bila satu direktori kunci tidak ada.
2. Cadangkan basis data, folder bukti dan setiap direktori kunci sebagai satu set, dengan cara yang dipilih.
3. **Setelah memulihkan**, sebelum membuka layanan, verifikasi:

   ```powershell
   dotnet UnitToko.RestoreDrill.dll verify --mongo-uri "<uri>" --database <nama> --evidence-root <folder bukti> --key-directories "<folder kunci>;<folder sertifikat>" --manifest manifest.json
   ```

   Kode keluar `0` dan `restore verified` berarti semua sama. Kode `1` mencetak setiap perbedaan (`FAIL collection missing: …`, `FAIL document count differs: …`, `FAIL validator or indexes differ: …`, `FAIL evidence object missing: …`, `FAIL key directory missing: … (without it protected sessions, sign-in state and provenance seals cannot be read)`, `FAIL key file missing: …`, `FAIL key file differs: …`). Jangan membuka layanan; pulihkan ulang dari cadangan lain dan laporkan perbedaannya.
4. Jalankan API pada salinan pulihan dengan konfigurasi yang menunjuk ke direktori kunci pulihan. API memuat cincin kunci (uji protect/unprotect) dan cincin segel saat mulai, dan menolak mulai bila kunci hilang: `Persistent protected identity key material is missing or invalid.` Lanjutkan hanya bila `/health/ready` menjawab 200.

Manifest ditangkap saat penulisan berhenti. Bila penulisan berjalan selama pencadangan, perbedaan yang muncul adalah perubahan nyata, bukan kesalahan alat.

## Latihan berkala (data sintetis)

```powershell
pwsh -NoProfile -File backend/tools/restore-drill.ps1 -MongodPath ./.tools/mongodb/mongodb-win32-x86_64-windows-8.2.12/bin/mongod.exe -Documents 2000 -EvidenceObjects 50
```

Skrip membangun alat latihan dan API (Release), lalu menjalankan latihan. Di mesin bersama, jalankan lewat antrean berat.

Latihan menjalankan `mongod` sementara di `127.0.0.1:27091` (bukan basis data pengembangan 27028) dan API di port berikutnya (27092). Urutannya:

1. Membuat kunci sintetis: sertifikat RSA 2048 sekali pakai (kata sandi hanya di memori), cincin kunci Data Protection dan cincin kunci segel di folder `keys`, sertifikat di folder `certificates`.
2. Menerapkan seluruh skema, mengisi baris dan objek bukti sintetis, serta satu catatan `restoreDrillProtected` berisi nilai sesi yang dilindungi kunci dan satu segel provenance.
3. Menangkap manifest (koleksi, bukti, `keys`, `certificates`), menghentikan node secara bersih, menyalin `db`, `evidence`, `keys` dan `certificates` sekaligus (cadangan), lalu menyalin lagi ke lokasi baru (pemulihan).
4. Menyalakan node pada salinan, memverifikasi manifest, membaca kembali nilai sesi terlindung dan memverifikasi segel memakai kunci pulihan, lalu menyalakan API (Production, profil `release1`, `Integrity:SealsRequired=true`) pada node dan kunci pulihan sampai `/health/ready` menjawab 200.
5. Kontrol negatif: (a) menghapus satu objek bukti, verifikasi wajib menolak; (b) menahan folder `keys` dari salinan, verifikasi wajib melaporkan `key directory missing: keys`, pembacaan ulang wajib gagal dan API wajib menolak mulai.

Hasil di `tmp/restore-drill/<waktu>/drill-report.json` (juga dicetak), dengan `backupMs` (lama pencadangan) dan `recoveryMs` (salin pemulihan + node siap + verifikasi + baca ulang + API siap). Log API ada di `api-restored.log` dan `api-without-keys.log`. Latihan menghapus sendiri folder `source`, `backup` dan `restore` yang dibuatnya; laporan, manifest dan log tetap.

## Hasil latihan lokal

17 Desember 2026 (latihan `j15-drill-2`), `mongod` 8.2.12, skema 123 (373 koleksi), 2.000 baris dan 50 objek bukti sintetis, direktori kunci `keys` (3 file) dan `certificates` (1 file), cadangan 233 MB. Hasil `passed`: verifikasi tanpa perbedaan, nilai sesi terlindung terbaca dan segel valid dengan kunci pulihan, API menjawab `/health/ready` 200 pada salinan pulihan. Kontrol negatif terdeteksi: `evidence object missing`, `key directory missing: keys`, pembacaan ulang gagal, API menolak mulai.

| Langkah | Waktu |
| --- | --- |
| Penerapan skema (persiapan latihan) | 133,8 s |
| Penangkapan manifest | 0,5 s |
| **Pencadangan (salin db, bukti, kunci setelah berhenti)** | **1,1 s** |
| Salin pemulihan | 1,4 s |
| Node pulih siap | 2,0 s |
| Verifikasi | 1,0 s |
| Baca ulang data terlindung | 0,02 s |
| API siap pada salinan | 1,7 s |
| **Total pemulihan (salin + siap + verifikasi + baca ulang + API)** | **6,2 s** |

Mesin bersama sedang menjalankan uji pekerja lain; penerapan skema lambat karena itu, bukan bagian dari pemulihan.

Latihan sebelumnya (tanpa direktori kunci):

20 Oktober 2026, `mongod` 8.2.12, skema 118 (358 koleksi), 20.000 baris dan 200 objek bukti sintetis, cadangan 270 MB. Hasil `passed`, kontrol negatif terdeteksi (`evidence object missing`).

| Langkah | Waktu |
| --- | --- |
| Penerapan skema (persiapan latihan) | 44,8 s |
| Penangkapan manifest | 0,5 s |
| Pencadangan (salin file setelah berhenti) | 1,3 s |
| Salin pemulihan | 1,5 s |
| Node pulih siap | 2,0 s |
| Verifikasi | 1,9 s |
| **Total pemulihan (salin + siap + verifikasi)** | **5,4 s** |

Mesin pengembang sedang menjalankan batch uji lain saat latihan; angka ini batas atas untuk volume sintetis tersebut. Volume produksi akan lebih besar; ulangi latihan dengan `-Documents` dan `-EvidenceObjects` yang mendekati data nyata setelah hosting ditetapkan (Phase F), dan catat RTO dari hasil itu.
