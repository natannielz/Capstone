# Penyimpanan bukti pribadi dan OCR di Linux

Status: menunggu persetujuan pemilik. Branch `feat/linux-evidence`, satu PR ke `staging`.

## Tujuan

Pemilik memakai VPS Ubuntu 24.04, bukan Windows Server. Unggah/unduh bukti (bukti bayar, foto katalog, bukti terima barang, dokumen pemasok) dan OCR harus jalan di Linux dengan perlindungan yang sama kuatnya dengan Windows.

- **Tujuan:** jalur Linux untuk penyimpanan, pembatas proses pembantu, OCR, raster PDF, dekoder gambar, dekoder video; tes setara hijau di Linux; runbook dan README diperbarui; deploy ke VPS.
- **Bukan tujuan:** kontainer/Docker, penyimpanan objek (S3), distro lain, ARM, mengubah perilaku Windows.
- **Yang membuat ini gagal walau "jalan":** pemeriksaan dilonggarkan supaya lolos, versi OCR diganti paket sistem, tes Windows berubah arti, batas 60 detik dinaikkan.

## Keadaan sekarang (hasil baca kode)

- 26 berkas di `backend/src` terkunci ke Windows. 12 berisi API Windows sungguhan; sisanya hanya penjaga `IsWindows()`.
- Logika simpan (`.part` → `.ready` → `.original`, salin + SHA-256 + verifikasi) sudah portabel. Yang khusus Windows: ACL/SID, NTFS, reparse point, `FileStamp`, `ReOpenFile`.
- Pembatas proses Windows (Job Object) membatasi memori, waktu CPU, satu proses, mati saat induk menutup. **Ia tidak memutus jaringan**; runbook menyerahkan itu ke identitas layanan dan firewall. Di Linux kita memutusnya langsung, jadi lebih kuat.
- Semua biner pembantu dikunci ke build Windows: roda tesserocr komunitas, roda pypdfium2 `win_amd64` (hash-nya konstanta di kode), ffmpeg win64, pustaka native Magick `win-x64`.
- Bootstrap PDF memakai `st_file_attributes`, yang tidak ada di Linux.
- CI (Ubuntu) membuang setiap berkas tes yang menyebut `Windows` atau `UNITTOKO_`, jadi tes Linux baru perlu jalur sendiri.

## Pendekatan pembatas proses

| | A. Peluncur + cgroup v2 + seccomp (dipilih) | B. Unit systemd per pembantu (socket) | C. `sudo` + `systemd-run` |
| --- | --- | --- | --- |
| Cara kerja | Layanan diberi sub-cgroup (`Delegate=`). Tiap pembantu dijalankan lewat peluncur kecil yang masuk cgroup baru, memasang batas, lalu `exec` | Tiap pembantu jadi unit systemd dengan `PrivateNetwork`, `MemoryMax`, akun lain | Skrip milik root memanggil `systemd-run` |
| Hak saat jalan | Tanpa root | Tanpa root, tapi unit dipasang root | API/worker punya jalur ke root |
| Sama dengan Windows | Ya: argumen, stdin, kode keluar, memori puncak | Tidak: argumen, kode keluar dan berkas yang bisa di-seek harus lewat protokol baru | Ya |
| Kode baru | Sedang (~150 baris peka keamanan) | Paling banyak | Paling sedikit |
| Risiko | Filter seccomp kita tulis dan uji sendiri | Tes butuh root tiap kali; ffmpeg butuh stdin yang bisa di-seek | `NoNewPrivileges` di API harus dimatikan |

**Dipilih A.** C melemahkan API. B paling ketat tapi mengubah protokol pembantu yang sudah teruji dan menjauh dari jalur Windows.

## Rancangan

### 1. Penyimpanan (pekerja Opus)

- `WindowsLocalEvidenceStore` menjadi `LocalEvidenceStore` yang netral; bagian khusus OS pindah ke belakang satu antarmuka internal akar penyimpanan (validasi jalur, validasi daun, validasi berkas terbuka, buka berkas). Windows memakai kode lamanya tanpa perubahan perilaku.
- `LinuxPrivateStorageRoot`:
  - jalur absolut; sistem berkas harus `ext4` atau `xfs` menurut `/proc/self/mountinfo` (menolak tmpfs, NFS, CIFS, FUSE, overlay);
  - setiap komponen dari `/` sampai akar: direktori asli (bukan symlink), pemilik `root` atau akun layanan, tidak bisa ditulis grup/lainnya;
  - akar: pemilik akun layanan, mode tepat `0700`;
  - berkas: dibuka dengan `O_NOFOLLOW|O_CLOEXEC`, dibuat dengan `O_EXCL` mode `0600`; setelah terbuka diperiksa `fstat`: berkas biasa, pemilik akun layanan, mode `0600`, satu tautan;
  - tidak ada perbaikan otomatis; gagal berarti penyimpanan tidak tersedia.
- `FileStamp` Linux = perangkat + inode + ukuran dari `fstat`. Pegangan untuk pembantu dibuka ulang hanya-baca lewat `/proc/self/fd/N`.
- Tambahan: `fsync` direktori setelah membuat berkas (di Windows hal ini belum dijamin).
- Linux tidak punya kunci berbagi wajib seperti Windows. Pengganti: direktori `0700` (hanya akun layanan dan root) ditambah `flock`. Asumsinya sama dengan Windows: pemilik tepercaya tidak mengubah isi dari luar aplikasi.
- Konfigurasi: bagian baru `Evidence:Private` dan `Evidence:PrivateVideo` dibaca di kedua OS; nama lama `Evidence:PrivateWindows` tetap diterima di Windows. `TrustedOperatorSids` harus kosong di Linux (yang dipercaya hanya root dan akun layanan). *(keputusan saya)*

### 2. Pembatas proses (pekerja Opus)

- Proyek baru `UnitToko.Confine`: program .NET kecil (pola yang sama dengan `UnitToko.ImageDecoder`), tanpa toolchain C. *(keputusan saya; alternatifnya C ~120 baris yang butuh gcc saat build)*
- Urutan peluncur: masuk cgroup baru → `RLIMIT_CPU` → `no_new_privs` → filter seccomp → `execve` pembantu. Kode pembantu tidak pernah jalan tanpa batas.
- Batas, padanan Job Object:

| Windows | Linux |
| --- | --- |
| Memori job | `memory.max`, `memory.swap.max=0` |
| Satu proses aktif | seccomp menolak `fork`/`vfork`/`clone` tanpa `CLONE_THREAD`, `clone3` → `ENOSYS`; `pids.max` kecil untuk utas |
| Waktu CPU | `RLIMIT_CPU` |
| Batas waktu dinding, mati saat induk tutup | induk menulis `cgroup.kill`, lalu menghapus cgroup |
| Memori puncak | `memory.peak` |
| (tidak ada) | **tanpa jaringan:** seccomp menolak `socket` selain `AF_UNIX`, dan `io_uring_setup` |

- Lingkungan anak kosong kecuali yang perlu; hanya stdin/stdout/stderr yang diwariskan.
- Pemeriksaan diri dekoder gambar (`ProcessConfinement`) versi Linux: membaca cgroup-nya sendiri dan `/proc/self/status` (`Seccomp: 2`, `NoNewPrivs: 1`); menolak jalan kalau batas tidak ada.
- `WindowsBoundedProcess` tidak diubah. Pemanggil memilih lewat satu titik per OS.

### 3. Pembantu dan versi terkunci

Model, skrip (`local_ocr.py`, `pdf_preprocess.py`) dan protokol tetap. Yang ditambah hanya build Linux dari versi yang sama:

| Komponen | Windows (tetap) | Linux (baru) |
| --- | --- | --- |
| tesserocr 2.11.0 | roda komunitas | roda yang dibangun CI (`linux-ocr-wheel.yml`) dari commit sumber terkunci, sha256 `0810b5de…98d1`; butuh cysignals 1.12.6 (`26a79edc…559c`) |
| Tesseract 5.5.3 | di dalam roda | roda resmi PyPI ternyata membawa 5.5.1, jadi dibangun dari commit sumber 5.5.3 (`db0ec62f`); terbukti `tesseract 5.5.3` di VPS pada 18 Des |
| Model `ind`, `eng` | hash sekarang | berkas dan hash yang sama |
| pypdfium2 5.13.0 | `47dcca2a…cedb` | roda `manylinux2014`, sha256 `81df25c1…91d8`; konstanta jadi satu hash per OS |
| Pillow 12.3.0 | dari konfigurasi | roda `cp312 manylinux`, sha256 `78cb2c68…5d91` |
| Python 3.12 | dari konfigurasi | build mandiri yang dikunci hash-nya di `/opt/unittoko`, bukan `python3` Ubuntu (supaya `apt upgrade` tidak mengubah berkas terkunci) *(keputusan saya)* |
| Magick.NET 14.17.2 | native `win-x64` | native `linux-x64` dari paket NuGet yang sama |
| ffmpeg/ffprobe n9.0 LGPL | BtbN win64 | BtbN linux64 dari keluarga rilis yang sama, hash dikunci di konfigurasi |
| ClamAV | 1.5.4 | `clamd` di loopback TCP; versi ditetapkan saat pasang (tanya dulu) |

Tiap hash diverifikasi dua kali: oleh skrip penyedia saat unduh, dan oleh aplikasi sebelum tiap pekerjaan (perilaku sekarang).

### 4. Layanan dan alat deploy

- Worker: tidak menambah paket; systemd `Type=exec` cukup. `AddWindowsService` tetap hanya di Windows.
- `backend/tools/UnitToko.Deployment/linux/`: skrip publish `linux-x64`, skrip penyedia aset terkunci, dua unit systemd (API, worker) dengan `Delegate=memory pids`, `NoNewPrivileges`, `ProtectSystem=strict`, akun sendiri; contoh berkas lingkungan; pemeriksaan pra-jalan (padanan `Test-WindowsDeployment.ps1`).
- Pemeriksaan kesehatan operator (`OperatorDependencies`) memakai jalur Linux.

### 5. Tes

- Tes Windows tidak disentuh.
- Kelas baru khusus Linux, setara dengan yang Windows: akar penyimpanan (symlink di tiap tingkat, mode salah, pemilik salah, sistem berkas salah, hardlink), simpan/terbit/buka, pegangan terverifikasi, pembatas proses (memori, CPU, fork ditolak, soket ditolak, batas waktu), dekoder gambar, OCR, raster PDF, video.
- Tes penyimpanan tidak butuh aset luar, jadi masuk Focused quality di CI (filter ditambah jalur untuk kelas Linux; tidak ada kelas lama yang keluar).
- Tes pembantu butuh aset terkunci: dijalankan di VPS, plus satu job manual di CI.
- Bukti di `tmp/evidence/linux-evidence/`.

## Urutan kerja

1. Penyimpanan Linux + tes (Opus).
2. Peluncur dan pembatas proses + tes (Opus).
3. Pembantu: dekoder gambar, OCR, raster PDF, video; penjaga `IsWindows()` dibuka (Sonnet).
4. Konfigurasi, kesehatan operator, alat deploy, CI (Sonnet).
5. Uji ujung ke ujung di Linux, satu review Opus, runbook + README, PR.
6. Deploy ke VPS.

## Yang butuh izin pemilik

- Dependensi/modul baru: proyek `UnitToko.Confine`; hash roda Linux di atas.
- Di VPS, untuk menjalankan tes sebelum deploy: .NET SDK di direktori sendiri (bukan paket sistem) dan aset OCR terkunci di `/opt/unittoko-test`. Tidak menyentuh Caddy maupun layanan lain.
- Deploy (nanti, ditanya lagi): runtime .NET ≥ 10.0.16, MongoDB, ClamAV, situs Caddy.
- Tidak ada perubahan skema.
