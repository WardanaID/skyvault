# SkyVault — Drone Footage Sync & Unified Cloud Gallery (WinUI 3)

Aplikasi desktop native Windows (**C# / .NET 9 + WinUI 3 Windows App SDK**) untuk menyinkronkan, membandingkan, menelusuri, dan memutar footage drone antara **Kartu Memori / Penyimpanan Lokal** dan **Multi-Akun Google Drive** dalam satu linimasa terpadu bergaya Google Photos.

## Fitur Utama

- **Komparasi Cerdas Berbasis Ukuran + MD5 Checksum**: Kebal terhadap nama file berulang pasca-format kartu memori (`DJI_0001.MP4`, `PTSC_0001.MP4`) dan otomatis mengenali file yang sudah pernah di-upload ke akun Google Drive mana pun.
- **Dual-Mode Autentikasi & Two-Phase Tail Commit Upload**: Mendukung login cepat 1-klik maupun `credentials.json` OAuth pribadi (terenkripsi DPAPI Windows) dengan mulus tanpa mereset indeks, dilengkapi mesin *Resumable Streaming Upload* **Two-Phase Tail Commit** (`<= 256 KB` komit akhir), antrean telemetri *real-time*, kartu progres melayang (*minimize/expand*), dan proteksi penutupan jendela saat upload berjalan.
- **Dukungan Penuh Ekosistem Drone (DJI & Potensic ATOM)**: Mengelompokkan video utama (`.MP4`, `.MOV`) dengan telemetri (`.SRT`), proxy resolusi rendah (`.LRF`, `.LRV`), thumbnail sidecar (`AUXF/.THM`), foto `.JPG`, serta RAW `.DNG`.
- **Pratinjau Hover Multi-Frame & Ikon Status Vektor Minimalis**: Pratinjau bergerak 5 *keyframe* (`320x180`) saat kursor berada di atas kartu video (baik dari Kartu SD maupun ekstraksi *IDR keyframe* langsung dari Google Drive untuk `.MP4`/`.mp4` berindeks `moov` di awal maupun akhir file), dipadukan dengan indikator status ikon vektor berbayangan lembut dan *grid* integer anti-*LayoutCycleException*.
- **Pemutar Streaming Cloud Langsung & Setelan Kualitas Stream**: Memutar video, foto, dan overlay HUD telemetri `.SRT` (`ALT`, `DIST`, `SPD`, `GPS`, `ISO/Shutter/EV`) langsung di dalam aplikasi dari Google Drive, lengkap dengan 4 mode kualitas stream (**Otomatis Adaptif**, **Hemat Data -95% Kuota** via *Virtual Faststart Keyframe Stream*, **Standar Buffer Ekstra**, dan **Asli Raw 2.7K/4K** ber-*prefetch* paralel 4 jalur HTTP/2).
- **Manajer File Google Drive & Log Diagnostik Terpadu**: Penjelajah berkas langsung di dalam aplikasi (buat folder, unggah, unduh, ubah nama, hapus), fitur **Quick Offload Staging** & **Kosongkan Ruang** aman berverifikasi MD5 server, serta penampil/penyalin log diagnostik lengkap (`%LocalAppData%\SkyVault\Logs\skyvault_diagnostics.log`).
- **Auto-Update Aplikasi Terintegrasi (GitHub Releases + Verifikasi SHA-256)**: Memeriksa versi rilis publik terbaru secara otomatis di latar belakang, menampilkan notifikasi pembaruan di bilah atas beserta catatan rilis, mengunduh installer dengan verifikasi integritas kriptografi `SHA256SUMS.txt`, memasang pembaruan secara senyap (*silent self-upgrade*), dan membuka kembali aplikasi secara otomatis.

## Struktur Solusi

- `src/SkyVault.Core` — Mesin pemindai media drone, streaming MD5 + SQLite WAL, parser `.SRT`, komparator multi-akun, autentikasi OAuth DPAPI + Rclone, *Two-Phase Tail Commit* upload, ekstraktor indeks `moov`/keyframe `.MP4` Cloud, dan logger diagnostik.
- `src/SkyVault.App` — Antarmuka native WinUI 3 (`net9.0-windows10.0.22621.0`, `win-x64`, *unpackaged self-contained*) dengan tema gelap `MicaBackdrop` dan *System Tray*.
- `tests/SkyVault.Tests` — Suite pengujian unit otomatis (`xUnit`, 20 pengujian).
- `.github/workflows/ci-release.yml` — Pipeline CI/CD GitHub Actions otomatis untuk *build*, *test*, bundel `rclone.exe`, dan publikasi paket portable `SkyVault-win-x64-portable.zip`.

## Cara Build & Menjalankan Secara Lokal

Pastikan **.NET 9 SDK** telah terpasang di Windows 10/11 (`x64`):

```powershell
# 1. Jalankan seluruh unit test otomatis
dotnet test tests/SkyVault.Tests/SkyVault.Tests.csproj -c Release

# 2. (Opsional untuk mode login Rclone lokal) Tempatkan rclone.exe x64 di src/SkyVault.App/Tools/rclone.exe

# 3. Publish paket mandiri (self-contained win-x64)
dotnet publish src/SkyVault.App/SkyVault.App.csproj -c Release -r win-x64 -p:Platform=x64 --self-contained true -o publish/SkyVault-win-x64

# 4. (Opsional) Bangun Installer Satu File SkyVault-Setup-win-x64.exe dengan Inno Setup 6
"C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DMyAppVersion=1.0.0 installer/SkyVault.iss
```

## CI/CD Otomatis & Paket Rilis (GitHub Actions)

Setiap *push* ke branch `main`, *pull request*, atau eksekusi manual (*Run workflow*) pada `.github/workflows/ci-release.yml` akan otomatis:
1. Menjalankan seluruh pengujian `SkyVault.Tests`.
2. Mengunduh binary resmi `rclone` Windows x64 dan mem-*publish* aplikasi native WinUI 3 `win-x64` secara *self-contained*.
3. Menghasilkan **dua format distribusi sekaligus**:
   - **`SkyVault-Setup-win-x64.exe`** — Installer Windows satu berkas `.exe` (Inno Setup 6, mendukung instalasi tanpa UAC per-pengguna maupun semua pengguna, pintasan *Start Menu* & *Desktop*, opsi jalan otomatis saat Windows menyala, dan *Uninstaller* resmi).
   - **`SkyVault-win-x64-portable.zip`** — Paket *portable* tanpa instalasi (ekstrak dan jalankan langsung).
4. Menerbitkan *GitHub Release* otomatis berisi kedua berkas di atas setiap kali *tag* versi seperti `v1.0.0` di-*push* (`git tag v1.0.0 && git push origin v1.0.0`).
