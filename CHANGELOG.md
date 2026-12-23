# Changelog SkyVault

Catatan lengkap perubahan, fitur baru, dan perbaikan pada setiap rilis SkyVault.

## [v1.2.3] - 2026-12-23

### Perbaikan Pembaruan Aplikasi (In-App Updater)
- **Perbaikan Error Kode Keluar 5 (*Access Denied*) pada Instalasi All-Users (`HKLM`)**: `AppUpdateService` kini mendeteksi instalasi All-Users di registry `HKLM` (termasuk direktori kustom di luar `Program Files`) serta izin tulis folder tujuan, lalu meneruskan `/ALLUSERS` atau `/CURRENTUSER` secara eksplisit bersama elevasi UAC bila diperlukan.
- **Konfigurasi Override Installer (`SkyVault.iss`)**: Menambahkan `commandline` pada `PrivilegesRequiredOverridesAllowed=dialog commandline` agar parameter `/ALLUSERS` dan `/CURRENTUSER` diterima penuh oleh Inno Setup saat pembaruan otomatis.
- **Pembersihan Proses Menggantung & Retry UAC Otomatis**: Memastikan proses `SkyVault.exe` berhenti penuh saat transisi update (`Environment.Exit(0)` *failsafe* + pembersihan proses target yang masih aktif), menambahkan *retry* elevasi UAC otomatis bila terjadi kode keluar `5`, serta menyimpan log ke `%LocalAppData%\SkyVault\Logs\last_failed_update_install.log` jika pemasangan gagal.

## [v1.2.2] - 2026-12-23

### Performa Linimasa & Favorit Skala Besar (1.000+ Klip)
- **Virtualisasi Tingkat Baris (*Row-Level Virtualization*) (`TimelineRowBuilder` & `TimelineCardRowControl`)**: Meratakan grup tanggal pada **Linimasa** dan **Favorit** menjadi baris header dan baris kartu berkolom tetap dengan *container recycling* (`CacheLength="1.5"`), menjaga jumlah elemen XAML aktif tetap ringan (`O(viewport)`) dan bebas jeda meski memuat 1.000+ klip dalam satu hari.
- **Sinkronisasi Scrubber & Optimasi Render Kartu (`ThumbnailBitmapCache`, `FootageCardControl`, `SyncStatusIcon`)**: Menyelaraskan *side scrubber* tanggal dan HUD aktif langsung ke baris tervirtualisasi sambil mempertahankan posisi gulir saat mengubah ukuran jendela/kolom, menambahkan *bounded LRU RAM cache* (220 `BitmapImage`, decode 320px fisik), menghapus kebocoran referensi UI kartu, serta mencegah *rebuild* SVG `SyncStatusIcon` yang berulang saat *recycle*.

### Cache Thumbnail Lokal di Drive Sumber & Ekstraksi Multi-Tier
- **Cache Thumbnail Portabel di Drive Sumber (`ThumbnailCachePathResolver`)**: Menyimpan thumbnail folder lokal langsung di folder tersembunyi `<FolderSumber>\.skyvault-cache\thumbs\` (otomatis diabaikan oleh `DroneMediaScanner`) dengan fallback transparan ke `%LocalAppData%\SkyVault\LocalThumbs\` untuk media *read-only*/SD card, penulisan atomik, validasi header JPEG/PNG, serta pembersihan otomatis file korup/0-byte.
- **Cache Metadata Media SQLite (`local_media_cache`)**: Menyimpan resolusi, durasi, dan path thumbnail file lokal di SQLite sehingga saat aplikasi dibuka kembali seluruh 1.000+ klip langsung tampil instan tanpa memindai ulang properti video satu per satu.
- **Ekstraktor 4-Tier & Antrean Prioritas Viewport (`ThumbnailExtractorService` & `MainViewModel.Thumbnails`)**: Memperbaiki thumbnail yang sebelumnya gagal tampil pada klip yang sebenarnya bisa diputar melalui fallback berlapis (sidecar `.THM` → Windows Shell `ThumbnailType.Image` pada file utama → `MediaComposition` GPU / WIC `BitmapDecoder` → headless `MediaPlayer` + D3D11), dijalankan paralel dengan prioritas LIFO untuk kartu yang sedang terlihat di layar serta *self-healing* otomatis saat `ImageFailed`.

### Optimasi Peta Penerbangan untuk Klaster `99+`
- **Pemuatan Bertahap saat Scroll (*Progressive Chunking*) (`FlightMapEngine` & `FlightMapPreviewCardControl`)**: Membatasi kartu pratinjau klaster `99+` hanya merender 12 baris awal saat *hover* (bebas lag) dan otomatis memuat 16 baris berikutnya secara bertahap ketika digulir mendekati bawah atau saat tombol footer diklik, sambil tetap memastikan klip *spotlight* langsung tampil di batch awal.
- **Kunci Klaster Ringkas & Optimasi Drawer**: Menggunakan hash SHA-256 ringkas untuk `NodeKey` klaster besar, mengintegrasikan `ThumbnailBitmapCache` + prioritas ekstraksi thumbnail pada Peta Penerbangan, serta membatasi `CacheLength="1.5"` pada drawer daftar penerbangan.

### Arsitektur & Pengujian
- **Modularisasi Basis Kode**: Memecah file besar di `SkyVault.Core`, `SkyVault.App`, kontrol WinUI reusable, dan suite pengujian ke modul domain yang ringkas (< 500 baris per file).
- **Cakupan Pengujian**: Menambahkan pengujian unit untuk cache drive sumber, pembersihan file korup, cache SQLite `local_media_cache`, paritas virtualisasi 1.200 klip, serta *progressive batching* klaster 250 klip (**139/139 unit test lulus**).

## [v1.2.0] - 2026-12-15

### Favorit, Tag Lintas Perangkat, & Skala Tampilan
- **Favorit & Tag dengan Sinkronisasi Cloud Google Drive (`FavoritesPage` & `FootageLabelEngine`)**: Menambahkan halaman **Favorit** di navigasi sidebar, lencana Favorit & Tag pada kartu klip, serta pencarian global berdasarkan tag. Status Favorit dan Tag disinkronkan lintas perangkat melalui properti Google Drive (`sv_lbl`/`sv_fav`/`sv_lbl_ts`/`sv_t*`) untuk akun OAuth maupun Rclone lengkap dengan rekonsiliasi stempel waktu.
- **Kontrol Cepat & *Morphing Sync Pill* di Media Viewer (`MediaViewerOverlay`)**: Pil status *"Tersinkron"* kini bertransisi halus menjadi ikon ringkas berdampingan dengan tombol cepat Favorit & Tag di samping judul klip, plus editor tag kustom ber-*autocomplete* pada panel detail samping.
- **Pengaturan Skala UI & Ukuran Teks (`UiScalingService` & `UiScalingPolicy`)**: Menambahkan pengaturan skala antarmuka dan ukuran teks di halaman Pengaturan dengan `UiScaleHostPanel` agar tata letak tetap proporsional di berbagai resolusi dan DPI layar.

### Peta Penerbangan Interaktif (Flight Map) & Optimasi Peta
- **Halaman Peta Penerbangan Baru (`FlightMapPage` & `FlightMapEngine`)**: Memetakan seluruh footage drone berkoordinat GPS ke peta satelit maupun jalan dengan pengelompokan (*clustering*) marker otomatis, filter sumber (*Semua*, *Cloud*, *Kartu Memori*), framing kamera otomatis, serta drawer daftar penerbangan di navigasi sidebar.
- **Animasi Lintasan Terbang & Kartu Pratinjau Cerdas**: Menampilkan animasi jalur `.SRT` lengkap dengan marker drone meluncur dan radar *takeoff* berbasis GPU Compositor, penempatan kartu pratinjau *trajectory-aware* agar tidak menutupi lintasan terbang, tombol pindah posisi sudut serta geser (*drag*) manual, dan akses langsung memutar klip di Media Viewer.
- **Optimasi Cache & Memori Ubin Peta (`MapTileCacheService` & `TelemetryMiniMapControl`)**: Validasi header gambar raster (`PNG`/`JPEG`/`WebP`/`GIF`) agar ubin laut OpenStreetMap berukuran kecil tetap tampil sempurna, decoding tetap 256×256 piksel, dan pemangkasan ketat tile aktif/off-screen untuk menekan penggunaan CPU, RAM, dan GPU.

### Keamanan, Enkripsi Token, & Migrasi .NET 10 LTS
- **Migrasi ke .NET 10 LTS**: Memperbarui proyek inti, aplikasi WinUI 3, unit test, serta pipeline CI/Release ke .NET 10 LTS.
- **Enkripsi Token Google Drive & Rclone via Windows DPAPI (`DpapiTokenProtector`)**: Kredensial OAuth dan token Rclone kini terenkripsi lokal mengikuti akun Windows pengguna dengan migrasi otomatis dari file konfigurasi plaintext lama.
- **Verifikasi Live Wajib & Proteksi Data Ketat**: Fitur *Kosongkan Ruang Kartu Memori* kini mewajibkan verifikasi langsung ke server Google Drive (*fail-closed*) sebelum menghapus file lokal, file *staging* Quick Offload dilindungi saat upload dibatalkan, serta pembaruan aplikasi menerapkan verifikasi `SHA-256` ketat dengan pemeriksaan header PE.
- **Rangkaian Uji *Fault-Injection* & Kebijakan Keamanan**: Menambahkan `FaultInjectionTests`, dokumen `SECURITY.md`, dan `LICENSE`.

### Wizard Login OAuth `credentials.json` & Pengalaman Pengguna
- **Panduan Setup OAuth 5 Langkah (`OAuthSetupWizardDialog`)**: Memprioritaskan jalur `credentials.json` pribadi lengkap dengan panduan interaktif 5 langkah, validasi tipe file JSON (menolak Service Account / Web Client), deteksi kendala Google Cloud umum, serta upgrade akun Rclone ke OAuth langsung di tempat.
- **Dialog Konfirmasi Keluar saat Transfer Aktif (`CloseTransferWarningDialog`)**: Menampilkan dialog peringatan kustom ketika jendela aplikasi ditutup saat proses upload atau salin sedang berjalan.

### Perbaikan Bug
- **Perbaikan Crash saat Membersihkan Memori (`FreeUpSpace`)**: Memperbaiki `COMException` (cross-thread UI update) pada `StagingAndCleanupService.ExecuteFreeUpSpaceAsync` dengan me-marshal pembaruan properti `UnifiedFootageItem` ke UI thread WinUI, melewati file lokal yang sedang terkunci per file secara aman, dan menambahkan penanganan error di `FreeUpSpaceDialog`.

## [v1.1.2] - 2026-12-08

### Pembaruan Aplikasi, Instans Tunggal, & Riwayat Changelog
- **Pencegahan Menjalankan Aplikasi Lebih dari 1 Instans (`SingleInstanceGuard`)**: Memastikan hanya satu instans SkyVault yang berjalan per sesi Windows. Membuka ulang aplikasi akan otomatis memulihkan dan memfokuskan jendela SkyVault yang sudah aktif (termasuk dari *System Tray* atau kondisi *minimized*).
- **Jendela Progres Pembaruan Aplikasi (`UpdateProgressWindow`)**: Menggantikan *silent update* dengan jendela progres visual 4 tahap (Unduh -> Verifikasi SHA-256 -> Pasang -> Jalankan Ulang) yang tetap tampil hingga proses instalasi Inno Setup selesai sambil memantau progres pemasangan file secara *real-time*.
- **Kartu Changelog Pasca-Update di Pojok Kanan Bawah**: Setelah pembaruan berhasil, SkyVault secara otomatis menampilkan kartu changelog versi terbaru di pojok kanan bawah (posisi dan animasi seragam dengan kartu upload) lengkap dengan tautan ke Changelog Lengkap.
- **Changelog Versi Terbaru & Lengkap di Pengaturan**: Menambahkan bagian Catatan Rilis & Changelog di halaman Pengaturan dengan pengalih tab *Versi Terbaru* dan *Versi Lengkap* serta dialog riwayat lengkap (`ChangelogDialog`) yang menggabungkan GitHub Releases dengan `CHANGELOG.md` lokal.

### Navigasi Linimasa & Media Viewer
- **Scrubber Tanggal Linimasa & HUD Tanggal**: Menambahkan penggeser tanggal cepat di tepi kanan linimasa lengkap dengan penanda tanggal aktif untuk lompat cepat antar hari/bulan.
- **Tata Letak Telemetri Adaptif & Transisi Geser Media**: Mencegah tumpang-tindih HUD telemetri dan minimap pada ukuran jendela kecil serta menambahkan transisi geser halus saat berpindah antar klip di Media Viewer.

## [v1.1.0] - 2026-12-08

### Peta Telemetri GPS Interaktif di Media Viewer
- **Peta Lintasan Terbang Real-Time (`.SRT`)**: Menampilkan jalur penerbangan GPS, interpolasi posisi dan arah hadap (*heading*) drone secara sinkron dengan pemutaran video di pojok kiri bawah Media Viewer (`TelemetryMiniMapControl`).
- **Kontrol Zoom, Perluasan Peta, & Tile Cache**: Mendukung mode tampilan ringkas maupun diperluas (*expandable*), zoom interaktif, *cache* ubin peta lokal (*slippy map tile cache*), serta pergeseran posisi otomatis di atas bilah kontrol pemutar video.

### Manajemen Klip & Transfer
- **Aksi Non-Destruktif "Salin ke" di Timeline**: Menyalin klip lokal maupun mengunduh-dan-menyalin klip *Cloud-Only* langsung dari Google Drive ke folder tujuan dengan pemantauan kecepatan dan progres *batch* secara *real-time*.
- **Responsivitas Explorer & Optimasi Pemindaian**: Membuka folder tujuan di Windows Explorer di luar *STA thread* WinUI 3 agar antarmuka bebas jeda, serta melewati pemindaian ulang yang tidak perlu ketika folder tujuan berada di luar sumber terindeks.

### Antarmuka, Pembaruan Aplikasi, & Lokalisasi
- **Dukungan Markdown pada Dialog Pembaruan (`AppUpdateDialog`)**: Catatan rilis kini dirender menggunakan parser dan komponen native GitHub-Flavored Markdown (`MarkdownTextView`) lengkap dengan heading, format teks, daftar, kode, tabel, kutipan/alert, dan tautan yang dapat diklik.
- **Animasi GPU & Tema Terang/Gelap Adaptif**: Transisi masuk/keluar berbasis GPU pada *selection pill* serta kartu HUD progres, kartu notifikasi *toast* solid beranimasi, dan penyesuaian palet warna adaptif *Light*/*Dark* di seluruh Media Viewer & HUD.
- **Lokalisasi Penuh Indonesia & Inggris (`i18n`)**: Penyempurnaan cakupan terjemahan Bahasa Indonesia dan Bahasa Inggris secara menyeluruh di seluruh halaman, dialog, kontrol, dan layanan.

## [v1.0.2] - 2026-12-03

- **Preservasi Tanggal Pengambilan Asli saat Upload ke Google Drive**: Sesi Resumable Upload dan unggahan pendamping `.SRT` kini menyertakan `createdTime`, `modifiedTime`, serta metadata `appProperties` (`captureUtc` & `captureLocal`) sesuai waktu pengambilan asli footage, bukan waktu sinkronisasi.
- **Akurasi Indeks Cloud & Prioritas Metadata**: Sinkronisasi indeks Google Drive tidak lagi menimpa waktu klip dengan `createdTime` upload server; kini memprioritaskan metadata pengambilan asli (`appProperties`, timestamp nama file kamera `DJI_`/`VID_`/`IMG_`, EXIF `imageMediaMetadata.time` untuk foto `.JPG`/`.DNG`, waktu telemetri `.SRT`, `modifiedTime` asli, serta tanggal folder arsip `yyyy-MM-dd`).
- **Pemulihan Otomatis (Self-Healing) Klip Lama di SQLite**: Klip yang sebelumnya telanjur tercatat menggunakan tanggal sinkronisasi dipulihkan otomatis ke tanggal pengambilan aslinya saat aplikasi dijalankan (`InitializeAsync`) maupun saat indeks disinkronkan ulang (`ReplaceAccountCloudFilesAsync`).
- **Konsistensi Staging PC & Drive Explorer**: Salinan buffer Quick Offload ke PC dan unggahan manual lewat Drive File Explorer kini mempertahankan timestamp pengambilan asli file.
- **Pengujian Otomatis**: Menambahkan rangkaian unit test komprehensif (`TimelineCaptureTimestampTests`) untuk memvalidasi keakuratan tanggal pada berbagai skenario sinkronisasi.

## [v1.0.1] - 2026-12-02

- **Pembaruan Aplikasi Otomatis (GitHub Releases)**: Penambahan fitur pengecekan rilis otomatis dari GitHub Releases, verifikasi integritas `SHA256SUMS.txt`, dan installer Windows x64 Inno Setup.
- **Perbaikan Telemetri & Geolokasi `.SRT`**: Perbaikan parsing kecepatan `HS`/`DS`, ikon status sinkronisasi grup linimasa, dan pencocokan nama lokasi otomatis (*reverse geocoding*) dari koordinat GPS `.SRT`.
- **Galeri Linimasa, Streaming Cloud Adaptif, & Multi-Akun Drive**: Rilis inti SkyVault dengan antarmuka WinUI 3 Mica, pratinjau hover `.MP4`, pemutar media Cloud adaptif + HUD kokpit `.SRT`, Quick Offload ke PC, serta dukungan multi-akun Google Drive (1-Klik Rclone & OAuth Kustom).
