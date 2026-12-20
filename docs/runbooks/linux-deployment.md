# Deploy ke server Linux (Ubuntu 24.04)

Status per 20 Desember 2026: terpasang di VPS pemilik, `https://unittoko.222.167.203.79.sslip.io`, dari commit `e44b4e2e` dengan profil `release1`. Login belum aktif (tenant Auth0 belum ada), unggah bukti dan OCR dimatikan, database kosong. Ini bukan penerimaan produksi.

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

Caddy meneruskan `/api/v1` dan `/auth` ke API, menyembunyikan `/health` dan `/openapi` (404), dan meneruskan sisanya ke Next.js tanpa cookie sesi. Aturannya sama dengan [templat Windows](../../backend/tools/UnitToko.Deployment/templates/Caddyfile.template).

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

## Yang belum

- **Login:** butuh tenant Auth0 dengan Actions OTP sesuai [identity-hosting.md](identity-hosting.md); pemilik membuat tenant dan memasukkan secret sendiri ke `/etc/unittoko/api.env`. Kunci identitas (`Identity__Keys__*`, sertifikat PKCS#12) juga belum dibuat.
- **Admin pertama:** belum ada jalur resmi; undangan hanya bisa dibuat orang yang sudah punya akses.
- **Bukti dan OCR:** kode Linux sudah lulus tes di CI, tetapi belum dinyalakan di server ini (butuh aset terkunci, ClamAV dan konfigurasi `Evidence:*`).
- **Cadangan:** belum ada jadwal cadangan MongoDB dan `/var/lib/unittoko`.
