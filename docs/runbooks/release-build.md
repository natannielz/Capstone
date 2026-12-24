# Build rilis yang dapat diulang

Build rilis dibuat dari commit yang tercatat, bukan dari folder kerja pengembang (Q12, [checklist utama](../quality/production-progress.md)). Alat versi dikunci:

| Alat | Kunci | Sumber |
| --- | --- | --- |
| .NET SDK | 10.0.401, `rollForward: disable` | `backend/global.json` |
| Node.js | 24.x | `frontend/package.json` (`engines`) |
| Paket npm | Lockfile, dipasang dengan `npm ci` | `frontend/package-lock.json`, `backend/contracts/package-lock.json` |
| Paket NuGet | Versi tetap per proyek | `*.csproj` |

## Pemeriksaan build bersih

```powershell
pwsh -NoProfile -File backend/tools/verify-clean-build.ps1 -NodePath <node24.exe>
```

Skrip membuat git worktree baru dari `HEAD`, lalu memeriksa versi SDK dan Node. Skrip menolak bila build masih merujuk alat lama (webpack-cli, gulp, grunt, bower, create-react-app, react-scripts). Setelah itu skrip menjalankan:

1. `dotnet restore` dan `dotnet build -c Release` untuk seluruh solusi;
2. `npm ci` untuk frontend dan generator kontrak;
3. pemeriksaan kontrak klien;
4. `next build` dengan profil rilis (`-Profile full` atau `release1`).

Laporan waktu per langkah, versi alat dan hasilnya tersimpan di `tmp/clean-build/<waktu>-report.json`. Worktree dihapus setelah selesai.

## Di CI

`quality.yml` (dijalankan manual) membangun solusi dan menjalankan tes unit backend yang mandiri, typecheck, lint dan tes frontend, serta pemeriksaan kontrak. `release-validation.yml` menjalankan seluruh tes backend dengan replica set Mongo sementara, build produksi frontend dan tes browser.
