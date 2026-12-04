# SkyVault — Drone Footage Auto-Sync & Unified Cloud Gallery

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0078D4?logo=windows)](https://github.com/WardanaID/skyvault/releases)
[![Framework](https://img.shields.io/badge/.NET%209-WinUI%203%20Native-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![CI & Release](https://github.com/WardanaID/skyvault/actions/workflows/ci-release.yml/badge.svg)](https://github.com/WardanaID/skyvault/actions/workflows/ci-release.yml)
[![Latest Release](https://img.shields.io/github/v/release/WardanaID/skyvault?label=Rilis%20Terbaru&color=10B981)](https://github.com/WardanaID/skyvault/releases/latest)

**SkyVault** adalah aplikasi desktop *native* Windows (**C# / .NET 9 + WinUI 3**) yang dirancang khusus bagi pilot drone untuk **menyinkronkan, membandingkan, mengelompokkan, memutar *streaming*, dan mengelola *footage* drone** antara **Kartu Memori (SD/MicroSD)**, **Penyimpanan Lokal PC**, dan **Banyak Akun Google Drive (*Multi-Vault*)** dalam satu galeri linimasa terpadu bergaya *Google Photos*.

![Galeri Linimasa Terpadu SkyVault](docs/screenshots/01-timeline-gallery.png)

---

## Mengapa SkyVault Dibuat?

Mengelola rekaman video drone beresolusi tinggi (2.7K / 4K / 5.1K) sering kali menimbulkan empat kendala utama:

1. **Nama File Berulang Pasca-Format Kartu Memori** — Kamera drone (seperti **DJI** dan **Potensic ATOM**) kembali menamai file dari `DJI_0001.MP4` atau `PTSC_0001.MP4` setiap kali MicroSD diformat, sehingga pencocokan nama biasa rawan menimpa atau meng-upload ulang file.
2. **Kuota Cloud Terpecah di Banyak Akun** — Ukuran *footage* yang besar membuat penyimpanan 15 GB pada satu akun Google cepat penuh, memaksa pengguna menyebar arsip ke beberapa akun Google Drive tanpa katalog terpusat.
3. **Sulit Menonton & Mengecek Telemetri Tanpa Unduh Penuh** — Membuka kembali video lama di cloud biasanya mengharuskan unduhan bergiga-giga hanya untuk melihat cuplikan atau mengecek data terbang (`.SRT`).
4. **Rasa Cemas Saat Mengosongkan Kartu SD** — Menghapus *footage* secara manual dari MicroSD berisiko menghilangkan klip yang ternyata gagal atau belum selesai ter-upload.

**SkyVault** menyelesaikan keempat masalah tersebut melalui pencocokan sidik jari **`Ukuran Byte + MD5 Checksum` lintas akun**, pemutar *streaming* cloud langsung ber-HUD telemetri `.SRT`, fitur **Quick Offload Staging** agar MicroSD bisa segera dicabut, serta pembersih ruang kartu memori yang terkunci ketat oleh verifikasi MD5 server.

---

## Tangkapan Layar Antarmuka

| Pemutar Streaming Cloud & HUD Telemetri `.SRT` | Sumber Kartu SD, Quick Offload & Kosongkan Ruang |
| :---: | :---: |
| ![Pemutar Video & HUD Telemetri](docs/screenshots/02-media-viewer-hud.png) | ![Sumber Kartu Memori & Kosongkan Ruang](docs/screenshots/03-sources-free-space.png) |
| **Antrean Sinkronisasi & Kontrol Bandwidth** | **Multi-Akun Google Drive (Multi-Vault)** |
| ![Antrean Sinkronisasi Cloud](docs/screenshots/04-sync-queue.png) | ![Multi-Akun Google Drive](docs/screenshots/05-multi-vault-accounts.png) |

### Manajer File Google Drive Bawaan

![Manajer File Google Drive](docs/screenshots/06-drive-explorer.png)

<details>
<summary><strong>📸 Panduan Mengganti Placeholder Tangkapan Layar (Klik untuk membuka)</strong></summary>

Seluruh gambar di atas saat ini menggunakan kartu *placeholder* siap pakai di dalam folder `docs/screenshots/`. Untuk menggantinya dengan tangkapan layar asli **tanpa perlu mengubah isi `README.md`**, cukup timpa (*overwrite*) keenam berkas berikut menggunakan nama file yang sama persis (disarankan resolusi **`1600 × 960 px`** atau **`1920 × 1080 px`** format `.png`):

| File Placeholder | Halaman / Tampilan yang Perlu Difoto |
| :--- | :--- |
| `docs/screenshots/01-timeline-gallery.png` | Halaman **Linimasa** saat kartu SD atau folder *footage* aktif (perlihatkan *Banner Kartu SD*, grup tanggal & lokasi GPS, badge resolusi/status pada kartu video, dan *Floating Upload Widget* di kanan bawah). |
| `docs/screenshots/02-media-viewer-hud.png` | Tampilan **Pemutar Media** saat memutar video ber-telemetri `.SRT` dengan tombol **HUD Telemetri** aktif serta panel kanan **Detail & Verifikasi Integritas** terbuka. |
| `docs/screenshots/03-sources-free-space.png` | Halaman **Sumber & Kartu SD** (memperlihatkan kartu memori terdeteksi, *Buffer Staging PC*, dan folder pantauan) atau dialog **Kosongkan Ruang Kartu Memori**. |
| `docs/screenshots/04-sync-queue.png` | Halaman **Antrean Sinkronisasi** yang menampilkan kecepatan upload *real-time*, estimasi selesai (ETA), pembatas *bandwidth*, dan daftar klip antrean. |
| `docs/screenshots/05-multi-vault-accounts.png` | Halaman **Akun Google Drive** yang memperlihatkan akun terhubung, indikator kuota penyimpanan, serta badge *Target Upload Aktif* *(samarkan alamat email pribadi bila repositori bersifat publik)*. |
| `docs/screenshots/06-drive-explorer.png` | Halaman **Manajer File Drive** saat membuka folder *footage* drone di Google Drive lengkap dengan bilah aksi dan kolom MD5. |

</details>

---

## Fitur Unggulan

### 1. Galeri Linimasa Terpadu & Geolokasi Otomatis
- Menggabungkan *footage* dari MicroSD drone, folder lokal PC, dan seluruh akun Google Drive ke dalam satu linimasa kronologis.
- **Geolokasi Otomatis dari `.SRT`**: Mengekstrak koordinat GPS penerbangan dan menerjemahkannya secara otomatis menjadi nama wilayah administratif (*Kecamatan/Daerah, Kota/Kabupaten, Provinsi*) menggunakan cache grid SQLite (`~1.1 km`) yang hemat kuota jaringan.
- **Pratinjau Hover 5 Keyframe**: Arahkan kursor (*hover scrub*) di atas kartu video untuk melihat pratinjau bergerak 5 *keyframe* (`320×180`) baik untuk file lokal maupun ekstraksi *keyframe* langsung dari Google Drive.
- **Filter & Pencarian Instan**: Saring berdasarkan status (*Semua*, *Belum Di-upload*, *Sudah di Cloud*, *Di Kartu Memori*), tipe media (*Video* atau *Foto & RAW*), akun Google Drive, kata kunci lokasi/nama file, serta penggeser ukuran kartu (*grid zoom*).
- **Pindahkan ke Direktori Tujuan (Lokal & Cloud)**: Pilih satu atau beberapa klip di linimasa lalu klik **Pindahkan ke** untuk memindahkan file lokal (beserta `.SRT`/`.LRF`/`.THM`) secara langsung, atau otomatis mengunduh berverifikasi MD5 dan memindahkannya ke folder tujuan bila klip hanya tersedia di Google Drive (*Cloud-Only*).

### 2. Anti-Duplikat Cerdas Berbasis Ukuran + MD5 Checksum
- Mencocokkan sidik jari kriptografi MD5 secara *streaming* yang di-cache di database lokal SQLite WAL.
- Tetap akurat 100% walaupun nama file berulang setelah kartu memori diformat (`DJI_0001.MP4`, `PTSC_0001.MP4`) dan mencegah upload ganda lintas seluruh akun Google Drive yang terhubung.

### 3. Dukungan Ekosistem File Pendamping Drone (DJI & Potensic ATOM)
- Mengenali dan mengelompokkan file video utama (`.MP4`, `.MOV`) bersama file pendampingnya secara otomatis:
  - Data telemetri penerbangan (`.SRT`) — ikut di-upload mendampingi video utama.
  - Video *proxy* resolusi rendah (`.LRF`, `.LRV`) — dipakai untuk pemutaran lokal instan dan opsional untuk ikut di-upload.
  - *Thumbnail sidecar* (`AUXF` / `.THM`), foto standar (`.JPG`), hingga foto mentah RAW (`.DNG`).

### 4. Multi-Vault Google Drive (Login 1-Klik & OAuth Kustom)
- **Mode Login 1-Klik (Direkomendasikan)**: Menggunakan engine resmi Rclone yang sudah terverifikasi — langsung login lewat browser tanpa perlu membuat proyek Google Cloud Console, tanpa file `credentials.json`, dan bebas batas kedaluwarsa token 7 hari.
- **Mode OAuth Kustom (`credentials.json`)**: Mendukung kredensial Google Cloud pribadi dengan penyimpanan rahasia terenkripsi **Windows DPAPI**.
- **Pemantauan Kuota Cerdas**: Menampilkan sisa ruang akurat untuk akun Gmail personal maupun pemakaian aktual untuk akun organisasi / Google Workspace, serta memudahkan pergantian **Target Upload Aktif** kapan saja.

### 5. Mesin Sinkronisasi Tangguh & Quick Offload (Cabut SD Cepat)
- **Two-Phase Tail Commit Upload**: *Resumable streaming upload* dengan komit akhir `<= 256 KB` dan verifikasi MD5 langsung dari respons server Google Drive.
- **Quick Offload ke Buffer Staging PC**: Menyalin klip baru dengan cepat dari MicroSD ke SSD/HDD PC agar kartu memori drone bisa segera dicabut untuk terbang kembali, sementara SkyVault meng-upload ke cloud di latar belakang dan membersihkan buffer staging otomatis setelah MD5 cocok.
- **Kontrol Penuh**: Jeda/lanjutkan antrean, pembatas kecepatan (*Bandwidth Limiter*: Tanpa Batas, 2 MB/s, 5 MB/s, 10 MB/s, 20 MB/s), pemulihan otomatis antrean yang terputus saat aplikasi dibuka ulang, kartu progres melayang (*Floating Upload Widget*), serta berjalan senyap di *System Tray*.

### 6. Pemutar Streaming Cloud & Kokpit HUD Telemetri `.SRT`
- Tonton video dan foto yang hanya tersimpan di cloud (*Cloud-Only*) secara langsung tanpa mengunduh seluruh file ke PC.
- **4 Mode Kualitas Streaming Cloud**:
  1. **Otomatis (Adaptif Jaringan)** — Menyesuaikan strategi *streaming* dengan kecepatan internet.
  2. **Hemat Data (-95% Kuota)** — Menggunakan *Virtual Faststart Keyframe Stream* untuk memutar tinjauan video beresolusi tinggi dengan konsumsi kuota sangat kecil.
  3. **Standar (Buffer Ekstra)** — Menjaga kelancaran pemutaran pada koneksi fluktuatif.
  4. **Asli (Raw 2.7K / 4K / 5.1K)** — *Streaming* kualitas penuh dengan *prefetch* paralel HTTP/2.
- **Overlay HUD Penerbangan**: Menampilkan ketinggian (`ALT`), jarak (`DIST`), kecepatan horizontal & vertikal (`SPD` / `V-SPD`), koordinat `GPS`, serta parameter kamera (`ISO`, *Shutter*, `EV`) secara sinkron mengikuti detik video.

### 7. Kosongkan Ruang Kartu Memori Tanpa Risiko (*Verified Free Up Space*)
- Hanya menampilkan dan mengizinkan penghapusan file lokal di kartu SD yang **terbukti memiliki salinan identik 100% (Ukuran Byte + MD5 Checksum)** di Google Drive.
- Dilengkapi opsi **verifikasi langsung (*live check*) ke server Google Drive** tepat sebelum file dihapus, sementara klip yang belum ter-upload dikunci secara otomatis.

### 8. Manajer File Drive, Dwibahasa, Tema Mica & Auto-Update
- **Manajer File Google Drive Terpadu**: Jelajahi folder cloud, buat folder baru, upload manual, unduh ke PC, ubah nama, dan hapus berkas langsung di dalam aplikasi.
- **Personalisasi Antarmuka**: Mendukung **Bahasa Indonesia** & **English** secara *real-time*, serta tema visual Windows 11 *Mica* (*Gelap Sinematik*, *Terang*, atau *Ikuti Sistem*).
- **Log Diagnostik & Auto-Update**: Pencatatan diagnostik lengkap yang mudah disalin saat terjadi kendala jaringan, ditambah fitur pembaruan aplikasi otomatis dari *GitHub Releases* berverifikasi integritas kriptografi `SHA-256`.

---

## Alur Penggunaan Singkat

1. **Hubungkan Google Drive** — Buka menu **Akun Google Drive**, lalu klik **Hubungkan Google Drive (1-Klik)** untuk menautkan satu atau beberapa akun penyimpanan cloud.
2. **Colokkan Kartu Memori Drone** — Masukkan MicroSD drone ke PC; SkyVault otomatis mendeteksinya lewat *Device Watcher* dan menampilkan *Smart SD Banner* di bagian atas **Linimasa**.
3. **Mulai Sinkronisasi atau Quick Offload** — Isi label sesi/lokasi bila diinginkan (mis. *Pantai Melasti*), lalu klik **Sync Klip Baru** untuk upload langsung atau **Quick Offload ke PC** bila kartu memori ingin segera dicabut.
4. **Telusuri & Putar Rekaman** — Klik klip mana pun di linimasa untuk memutar video (lokal maupun *streaming* cloud) lengkap dengan **HUD Telemetri** dan rincian kecocokan MD5.
5. **Kosongkan Kartu Memori dengan Aman** — Setelah sinkronisasi selesai, klik **Kosongkan Ruang** untuk menghapus hanya file yang sudah terverifikasi aman 100% di Google Drive.

---

## Instalasi untuk Pengguna

Unduh paket rilis terbaru melalui halaman [**GitHub Releases**](https://github.com/WardanaID/skyvault/releases/latest):

- **Opsi 1 — Installer Resmi (`SkyVault-Setup-win-x64.exe`) *(Direkomendasikan)***  
  Installer satu berkas yang mendukung pemasangan tanpa UAC per-pengguna maupun seluruh pengguna, membuat pintasan *Start Menu* & *Desktop*, opsi jalan otomatis bersama Windows, serta mendukung *auto-update* satu klik.
- **Opsi 2 — Paket Portable (`SkyVault-win-x64-portable.zip`)**  
  Tanpa instalasi — cukup ekstrak seluruh isi arsip `.zip` ke folder pilihan Anda lalu jalankan `SkyVault.exe`.

> **Persyaratan Sistem:** Windows 10 (64-bit, versi 1809+) atau Windows 11 (64-bit). Seluruh *runtime* .NET 9, Windows App SDK, dan engine `rclone` sudah dibundel secara mandiri (*self-contained*), sehingga pengguna tidak perlu menginstal komponen tambahan.

---

## Struktur Proyek & Penyimpanan Lokal

```text
SkyVault/
├── src/
│   ├── SkyVault.Core/        # Mesin pemindai media drone, SQLite WAL, MD5 streaming, parser .SRT,
│   │                         # reverse geocoding, multi-vault sync, Two-Phase Tail Commit, & updater
│   └── SkyVault.App/         # Antarmuka native WinUI 3 (Mica, MVVM, pemutar cloud, HUD, System Tray)
├── tests/
│   └── SkyVault.Tests/       # Pengujian unit otomatis (xUnit — 36 pengujian inti)
├── installer/
│   └── SkyVault.iss          # Skrip Inno Setup 6 untuk membangun installer Windows x64
├── docs/
│   └── screenshots/          # Aset tangkapan layar dokumentasi aplikasi
└── .github/workflows/
    └── ci-release.yml        # Pipeline CI/CD otomatis (Build, Test, Bundle Rclone, & Release)
```

Data konfigurasi dan cache lokal disimpan secara rapi di dalam direktori profil pengguna Windows (`%LocalAppData%\SkyVault\`):
- Database katalog, cache MD5 & geolokasi: `%LocalAppData%\SkyVault\skyvault.db`
- Buffer *Quick Offload Staging* default: `%LocalAppData%\SkyVault\Staging\`
- Cache *thumbnail* & *hover keyframe*: `%LocalAppData%\SkyVault\Cache\`
- Catatan log diagnostik sistem: `%LocalAppData%\SkyVault\Logs\skyvault_diagnostics.log`

---

## Cara Build dari Kode Sumber (Pengembang)

Pastikan **.NET 9 SDK** telah terpasang pada Windows 10/11 (`x64`):

```powershell
# 1. Jalankan seluruh unit test otomatis (36 pengujian)
dotnet test tests/SkyVault.Tests/SkyVault.Tests.csproj -c Release

# 2. (Opsional untuk mode login 1-Klik lokal) Pastikan binary rclone x64 tersedia di:
#    src/SkyVault.App/Tools/rclone.exe

# 3. Publish aplikasi native WinUI 3 mandiri (self-contained win-x64)
dotnet publish src/SkyVault.App/SkyVault.App.csproj -c Release -r win-x64 -p:Platform=x64 --self-contained true -o publish/SkyVault-win-x64

# 4. (Opsional) Bangun installer satu file SkyVault-Setup-win-x64.exe menggunakan Inno Setup 6
"C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DMyAppVersion=1.0.1 installer/SkyVault.iss
```

---

## CI/CD Otomatis (GitHub Actions)

Workflow pada `.github/workflows/ci-release.yml` berjalan otomatis pada setiap *push* ke `main`, *pull request*, maupun pemicu manual (*workflow dispatch*) untuk:
1. Mem-build solusi dan menjalankan seluruh pengujian unit `SkyVault.Tests`.
2. Mengunduh *binary* resmi `rclone` Windows x64 terbaru dan mem-*publish* aplikasi WinUI 3 secara *self-contained*.
3. Membangun paket installer **`SkyVault-Setup-win-x64.exe`**, arsip **`SkyVault-win-x64-portable.zip`**, serta berkas checksum **`SHA256SUMS.txt`**.
4. Menerbitkan *GitHub Release* publik secara otomatis setiap kali *tag* versi di-*push* (contoh: `git tag v1.0.2 && git push origin v1.0.2`).
