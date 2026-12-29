# Deploy ke server Linux (Ubuntu 24.04)

Status per 29 Desember 2026: terpasang di VPS pemilik, `https://unittoko.222.167.203.79.sslip.io`, dengan profil `full` (API dan worker dari commit `28147701`). Login Auth0 aktif, unggah bukti dan OCR dimatikan, database baru berisi dua akun admin pertama (pemilik dan penyetuju). Ini bukan penerimaan produksi.

Berkas sumbernya ada di [backend/tools/UnitToko.Deployment/linux](../../backend/tools/UnitToko.Deployment/linux). Server ini dipakai bersama layanan lain; jangan mengubah layanan atau situs yang bukan milik Unit Toko.

## Susunan

| Bagian | Tempat | Akun | Mendengar di |
| --- | --- | --- | --- |
| Runtime ASP.NET Core 10.0.16 | `/opt/unittoko/dotnet` (bukan paket sistem) | root, hanya-baca | — |
| API (`unittoko-api.service`) | `/opt/unittoko/api` | `unittoko` | `127.0.0.1:5080` |
| Worker (`unittoko-worker.service`) | `/opt/unittoko/worker` | `unittoko` | — |
| Web Next.js (`unittoko-web.service`) | `/opt/unittoko/web` | akun sementara systemd | `127.0.0.1:3080` |
| MongoDB 8.2.12, replica set `unitToko` satu node | paket resmi MongoDB, ditahan (`apt-mark hold`) | `mongodb` | `127.0.0.1:27017` |
| Rahasia dan konfigurasi | `/etc/unittoko/*.env`, `mongo-*.pass` | root, mode `0600` | — |
| Data aplikasi | `/var/lib/unittoko` | `unittoko`, mode `0700` | — |
| Caddy | satu blok situs tambahan di `/etc/caddy/Caddyfile` | — | 80/443 |

MongoDB memakai kontrol akses: akun `admin` (root) dan akun aplikasi `unittoko` (readWrite + dbAdmin hanya di database `unit_toko_vps`). Kata sandinya dibuat di server oleh `install-host.sh` dan hanya ada di `/etc/unittoko`. Jangan menyalinnya ke chat atau Git.

Caddy meneruskan `/api/v1` dan `/auth` ke API, menyembunyikan `/health` dan `/openapi` (404), dan meneruskan sisanya ke Next.js tanpa isi cookie sesi. Next.js hanya menerima penanda `__Host-ut_session=1` kalau pengunjung punya sesi; tanpa penanda itu halaman kerja dan halaman login saling mengalihkan tanpa henti. Aturannya sama dengan [templat Windows](../../backend/tools/UnitToko.Deployment/templates/Caddyfile.template).

## Pemasangan pertama

Jalankan sebagai root dari salinan repo yang sudah teruji:

1. Cadangkan Caddyfile: `cp -a /etc/caddy/Caddyfile /root/Caddyfile.before-unittoko-$(date -u +%Y%m%dT%H%M%SZ)`.
2. `bash install-host.sh`: akun `unittoko`, direktori, runtime .NET (hash SHA-512 diperiksa), MongoDB dari repo resmi, replica set dan akun database. Aman dijalankan ulang.
3. Di mesin build, dengan SDK dari `backend/global.json`: `dotnet publish src/UnitToko.Api/UnitToko.Api.csproj -c Release -r linux-x64 --self-contained false -o out/api`, lalu hal yang sama untuk `UnitToko.Worker` ke `out/worker`. Salin ke `/opt/unittoko/api` dan `/opt/unittoko/worker`, pemilik root.
4. Tulis `/etc/unittoko/api.env` dan `worker.env` dari contoh `*.env.example`. `Mongo__Uri` berbentuk `mongodb://unittoko:<kata sandi dari mongo-app.pass>@127.0.0.1:27017/?replicaSet=unitToko&authSource=admin`.
5. Migrasi sekali, sebagai `unittoko`, sebelum API melayani:
   `systemd-run --wait --pipe --collect -p User=unittoko -p EnvironmentFile=/etc/unittoko/worker.env -p WorkingDirectory=/opt/unittoko/worker /opt/unittoko/dotnet/dotnet /opt/unittoko/worker/UnitToko.Worker.dll --migrate`
6. Pasang `unittoko-api.service` dan `unittoko-worker.service` di `/etc/systemd/system`, `systemctl daemon-reload`, `systemctl enable --now unittoko-api unittoko-worker`.
7. Frontend: build di server sebagai akun sementara (`systemd-run -p DynamicUser=yes -p StateDirectory=unittoko-build ...`) dengan `npm ci` lalu `npm run build`. Variabel `NEXT_PUBLIC_UNIT_TOKO_RELEASE`, `NEXT_PUBLIC_APP_URL` dan `UNIT_TOKO_API_ORIGIN` harus sama saat build dan saat jalan. Salin hasilnya ke `/opt/unittoko/web`, tulis `/etc/unittoko/web.env`, nyalakan `unittoko-web.service`.
8. Caddy: tempel `Caddyfile.site.template` dengan `@@PUBLIC_HOST@@` diganti, ke salinan Caddyfile, `caddy validate --config <salinan> --adapter caddyfile`, pasang, lalu `systemctl reload caddy`. Sertifikat TLS diterbitkan otomatis oleh Caddy.

## Memeriksa

- Dari server: `curl -H "Host: <host publik>" http://127.0.0.1:5080/health/ready` harus `{"status":"ready"}` (MongoDB tersambung dan migrasi terkini).
- Dari luar: `/` dan `/katalog` 200, `/api/v1/public/catalog` 200, `/health/ready` 404, `/api/v1/identity/session` 503 `identity_unavailable` selama login belum dikonfigurasi.
- Layanan lain di server tetap aktif: `systemctl is-active caddy` dan situs lain masih 200.

Bukti pemasangan 20 Desember ada di `tmp/evidence/linux-evidence/deploy-vps/` di PC pengembang.

## Memperbarui

Publish versi baru, salin ke direktori `.new`, tukar direktorinya, jalankan migrasi (langkah 5) bila ada migrasi baru, lalu `systemctl restart unittoko-api unittoko-worker`. Untuk frontend: build ulang (langkah 7), lalu `systemctl restart unittoko-web`. Simpan direktori lama sampai versi baru terbukti sehat.

## Cadangan MongoDB

Sejak 23 Desember, `unittoko-mongo-backup.timer` jalan setiap hari sekitar 19:30 UTC (02:30 WIB). Skrip `/usr/local/sbin/unittoko-mongo-backup` mengunci tulis sebentar (`fsyncLock`), mengarsip `/var/lib/mongodb` ke `/var/backups/unittoko/mongo-<waktu>.tar.gz` (hanya root, 0600), membuka kunci, lalu menghapus arsip yang lebih tua dari 7 hari. Cadangan ini ada di disk yang sama; salin ke tempat lain untuk perlindungan dari kerusakan server.

- Jalankan sekarang: `systemctl start unittoko-mongo-backup.service`, hasil di `journalctl -u unittoko-mongo-backup -n 3`.
- Memulihkan: `systemctl stop unittoko-api unittoko-worker mongod`, pindahkan `/var/lib/mongodb` ke nama lain, ekstrak arsip dengan `tar -C /var/lib -xzf <arsip>`, `chown -R mongodb:mongodb /var/lib/mongodb`, lalu `systemctl start mongod unittoko-api unittoko-worker` dan cek `/health/ready`.
- Uji baca 23 Desember: arsip pertama dibuka di instance sementara (port 27099) dan 373 koleksi terbaca, lalu instance itu dihapus.

Password admin MongoDB diganti 23 Desember (pernah terlihat di daftar proses saat pengecekan). Gunakan password hanya lewat variabel lingkungan atau berkas, jangan sebagai argumen `-p`.

## Mengaktifkan login (Auth0)

Sudah disiapkan di server (20 Desember): sertifikat kunci identitas `/etc/unittoko-identity/identity-keys.pfx` (milik `unittoko`, 0400, di folder `root:unittoko` 0750, karena `/etc/unittoko` 0700 tidak bisa dimasuki layanan; password acak hanya di `api.env`), direktori kunci `/var/lib/unittoko/identity-keys` (0700) dan `Identity__TrustedProxies__0=127.0.0.1` untuk Caddy. Sisanya dikerjakan pemilik, karena berisi secret:

1. Buat tenant Auth0. Di **Applications**, buat *Regular Web Application* "Unit Toko VPS":
   - Allowed Callback URLs: `https://unittoko.222.167.203.79.sslip.io/auth/callback`
   - Allowed Logout URLs: `https://unittoko.222.167.203.79.sslip.io/auth/signed-out`
   - Advanced → Grant Types: hanya *Authorization Code*. Token Endpoint Authentication: *Client Secret (Post)*. Algoritma tanda tangan RS256.
   - Connections: hanya database `Username-Password-Authentication`; matikan Google/social.
2. **Authentication → Database → Username-Password-Authentication**: matikan *Sign Ups*. Catat *Identifier* koneksi (`con_...`).
3. **Security → Multi-factor Auth**: nyalakan *One-time Password*, kebijakan *Always*. Di *Additional Settings*, nyalakan *Customize MFA Factors using Actions* (dipakai `challengeWith`/`enrollWith`) dan matikan *Allow Users to Skip MFA on Trusted Browsers* (Action 02 menuntut OTP baru setiap login). Dashboard memberi label *PRO MFA* pada OTP; cek lagi setelah masa trial habis.
4. **Actions → Library → Create Action** (trigger *Login / Post Login*) dua kali, isi dari `backend/integrations/auth0/v1/01-request-otp.cjs` lalu `02-assert-otp.cjs`. Di kedua Action, tambahkan secret:
   - `UNIT_TOKO_CLIENT_ID` = Client ID aplikasi
   - `UNIT_TOKO_CONNECTION_ID` = `con_...` dari langkah 2
   - `UNIT_TOKO_CALLBACK_URI` = `https://unittoko.222.167.203.79.sslip.io/auth/callback`
   - `UNIT_TOKO_CLAIMS_NAMESPACE` = `https://unittoko.222.167.203.79.sslip.io/`
   - `UNIT_TOKO_POLICY_VERSION` = `unit-toko-otp-v1`

   Deploy keduanya, lalu di **Actions → Triggers → post-login** pasang `01` lalu `02`, urut.
5. **User Management → Users**: buat akun pemilik, lalu pastikan emailnya terverifikasi (klik tautan verifikasi). Login ditolak kalau `email_verified` belum `true`.
6. Di server, `sudo nano /etc/unittoko/api.env`, ganti `Identity__Auth0__Enabled=false` dengan:

   ```
   Identity__Auth0__Enabled=true
   Identity__Auth0__Issuer=https://NAMA-TENANT.REGION.auth0.com/
   Identity__Auth0__PublicOrigin=https://unittoko.222.167.203.79.sslip.io
   Identity__Auth0__ClientId=...
   Identity__Auth0__ClientSecret=...
   Identity__Auth0__ConnectionId=con_...
   Identity__Auth0__ConnectionName=Username-Password-Authentication
   Identity__Auth0__ClaimsNamespace=https://unittoko.222.167.203.79.sslip.io/
   ```

   Issuer wajib diakhiri `/`. Simpan, lalu `sudo systemctl restart unittoko-api` dan `systemctl is-active unittoko-api`. Kalau tidak `active`, `journalctl -u unittoko-api -n 30` menunjukkan setelan mana yang ditolak (tanpa menampilkan secret).

Setelah ini halaman masuk Auth0 dan OTP bisa dicoba.

## Admin pertama

Setiap pemberian akses diajukan satu orang dan disetujui orang lain, jadi database baru butuh dua admin awal: pemilik (pengaju akses) dan satu orang kepercayaan (penyetuju akses, tidak bisa mengajukan). Perintah ini hanya jalan sekali, di database yang belum punya akun, dan setelah Auth0 aktif:

```
sudo systemd-run --wait --pipe --quiet --uid=unittoko --gid=unittoko \
  -p EnvironmentFile=/etc/unittoko/api.env \
  /opt/unittoko/dotnet/dotnet /opt/unittoko/api/UnitToko.Api.dll \
  bootstrap-access-admins --owner-email EMAIL-PEMILIK --approver-email EMAIL-PENYETUJU
```

Sebelum menjalankannya, pastikan API (`Release__Profile`) dan frontend (`NEXT_PUBLIC_UNIT_TOKO_RELEASE`) sudah memakai profil `full`. Profil `release1` menyembunyikan isian undangan di halaman masuk dan menutup pengaturan akses, jadi kode akan hangus tanpa bisa dipakai. Build `full` ada di `.next-full`, terpisah dari `.next`.

Jalankan sebagai `unittoko` (bukan root) supaya berkas kunci identitas tetap milik layanan. Hasilnya satu baris per orang: nomor undangan, kode undangan 64 karakter dan batas waktunya (72 jam). Kode hanya muncul sekali; serahkan langsung ke orangnya. Di halaman masuk, centang undangan, isi nomor dan kode, lalu masuk dengan akun Auth0 beremail yang sama. Dua akun bantu yang dibuat perintah ini tidak bisa login dan kedaluwarsa sendiri setelah 72 jam. Kedua orang harus memakai kodenya dalam 72 jam. Kalau salah satu atau keduanya hangus, perintah menolak jalan lagi dan pemilik sendirian tidak bisa menyetujui siapa pun; satu-satunya jalan adalah mengosongkan database (`unit_toko_vps`), menjalankan migrasi, lalu menjalankan perintah ini lagi. Jadi jalankan perintah ini hanya saat kedua orang siap login hari itu.

## Yang belum

- **Pengajuan akses:** pemilik dan penyetuju sudah login dengan undangan dan OTP (29 Desember 2026), tetapi satu pengajuan akses dan persetujuannya di server ini belum dicoba.
- **Bukti dan OCR:** kode Linux sudah lulus tes di CI, tetapi belum dinyalakan di server ini (butuh aset terkunci, ClamAV dan konfigurasi `Evidence:*`).
- **Cadangan `/var/lib/unittoko`:** folder bukti dan kunci identitas belum ikut dicadangkan; baru MongoDB (lihat bagian Cadangan).
