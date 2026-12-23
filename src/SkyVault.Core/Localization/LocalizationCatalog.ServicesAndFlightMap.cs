namespace SkyVault.Core.Localization;

internal static partial class LocalizationCatalog
{
    private static void AddServicesAndFlightMap(Dictionary<string, (string Id, string En)> t)
    {
        // Core Services User-Facing Messages (AppUpdateService, FootageCopyService, DriveResumableUploadEngine)
        t["UpdateNoPublicReleaseFormat"] = ("Belum ada rilis publik yang diterbitkan di GitHub Releases (versi terpasang: v{0}).", "No public release has been published on GitHub Releases yet (installed version: v{0}).");
        t["UpdateCheckHttpErrorFormat"] = ("Gagal memeriksa pembaruan dari GitHub (HTTP {0}).", "Failed to check for updates from GitHub (HTTP {0}).");
        t["UpdateCheckNetworkErrorFormat"] = ("Tidak dapat terhubung ke server rilis GitHub: {0}", "Unable to connect to GitHub release server: {0}");
        t["UpdateAlreadyLatestFormat"] = ("SkyVault sudah menggunakan versi terbaru (v{0}).", "SkyVault is already up to date (v{0}).");
        t["UpdateNewerAvailableFormat"] = ("Pembaruan v{0} tersedia (terpasang: v{1}).", "Update v{0} is available (installed: v{1}).");
        t["UpdateInstallerMissing"] = ("Berkas installer (.exe) belum tersedia pada rilis ini.", "Installer file (.exe) is not available for this release.");
        t["UpdateConnectingDownload"] = ("Menghubungi server unduhan GitHub Releases...", "Contacting GitHub Releases download server...");
        t["UpdateDownloadingProgressFormat"] = ("Mengunduh pembaruan v{0} ({1} / {2})...", "Downloading update v{0} ({1} / {2})...");
        t["UpdateInvalidPeError"] = ("Berkas unduhan tidak valid (bukan executable Windows yang sah).", "Downloaded file is invalid (not a valid Windows executable).");
        t["UpdateVerifyingSha256"] = ("Memverifikasi tanda tangan integritas SHA-256...", "Verifying SHA-256 cryptographic signature...");
        t["UpdateChecksumManifestMissing"] = ("Manifes checksum SHA256SUMS.txt tidak tersedia pada rilis ini. Pembaruan otomatis dibatalkan demi keamanan.", "SHA256SUMS.txt checksum manifest is missing from this release. Automatic update aborted for security.");
        t["UpdateChecksumDownloadFailedFormat"] = ("Gagal mengunduh manifes verifikasi SHA256SUMS.txt (HTTP {0}). Pembaruan dibatalkan demi keamanan.", "Failed to download SHA256SUMS.txt verification manifest (HTTP {0}). Update aborted for security.");
        t["UpdateChecksumEntryMissingFormat"] = ("Entri SHA-256 untuk '{0}' tidak ditemukan pada SHA256SUMS.txt. Pembaruan dibatalkan demi keamanan.", "No SHA-256 entry found for '{0}' in SHA256SUMS.txt. Update aborted for security.");
        t["UpdateInsecureUrlError"] = ("Tautan unduhan pembaruan harus menggunakan HTTPS yang aman.", "Update download URLs must use secure HTTPS.");
        t["UpdateSha256MismatchFormat"] = ("Verifikasi integritas SHA-256 gagal! Unduhan kemungkinan rusak (diharapkan {0}..., diterima {1}...).", "SHA-256 integrity check failed! Download may be corrupted (expected {0}..., got {1}...).");
        t["UpdateIntegrityVerified"] = ("Integritas terverifikasi. Menyiapkan pemasangan otomatis...", "Integrity verified. Preparing automatic installation...");

        t["CopySvcAlreadyAtDest"] = ("File sumber sudah berada di direktori tujuan", "Source file is already in the destination folder");
        t["CopySvcIdenticalAtDest"] = ("Salinan identik (MD5 cocok) sudah ada di tujuan", "Identical copy (MD5 match) already exists in destination");
        t["CopySvcCopyingLocal"] = ("Menyalin file lokal ke direktori tujuan...", "Copying local file to destination folder...");
        t["CopySvcCopyingFile"] = ("Menyalin file ke direktori tujuan...", "Copying file to destination folder...");
        t["CopySvcAccountMissingFormat"] = ("Akun Google Drive untuk '{0}' tidak ditemukan atau belum terhubung.", "Google Drive account for '{0}' was not found or is not connected.");
        t["CopySvcDownloadingFromDriveFormat"] = ("Mengunduh dari Google Drive ({0})...", "Downloading from Google Drive ({0})...");
        t["CopySvcSavingDownload"] = ("Menyimpan hasil unduhan ke direktori tujuan...", "Saving downloaded file to destination folder...");
        t["CopySvcNoSourceFound"] = ("Sumber file lokal maupun Google Drive tidak ditemukan.", "Neither local source nor Google Drive source was found.");

        t["EngineSourceFileMissing"] = ("File sumber footage tidak ditemukan untuk di-upload.", "Source footage file was not found for upload.");
        t["EnginePreparingDestFolder"] = ("Menyiapkan folder tujuan di Google Drive...", "Preparing destination folder on Google Drive...");
        t["EngineOpeningResumable"] = ("Membuka sesi Resumable Upload Google Drive...", "Opening Google Drive resumable upload session...");
        t["EngineFinalCommitTail"] = ("Menyelesaikan komit akhir di server Google Drive...", "Finalizing upload commit on Google Drive server...");
        t["EngineResumingFromOffsetFormat"] = ("Melanjutkan upload dari {0}...", "Resuming upload from {0}...");
        t["EngineStreamingData"] = ("Mengirim stream data ke Google Drive...", "Streaming data to Google Drive...");
        t["EngineVerifyingServerMd5"] = ("Memverifikasi sidik jari MD5 di server Google Drive...", "Verifying MD5 checksum on Google Drive server...");
        t["EngineMd5MismatchFormat"] = ("Integritas MD5 server tidak cocok! Lokal={0}, Cloud={1}", "Server MD5 checksum mismatch! Local={0}, Cloud={1}");
        t["EngineUploadingSrt"] = ("Mengunggah file telemetri pendamping (.SRT)...", "Uploading companion telemetry (.SRT)...");
        t["EngineCheckingProfileQuota"] = ("Memeriksa profil & kuota Google Drive...", "Checking Google Drive profile & storage quota...");
        t["EngineIndexingPathFormat"] = ("Mengindeks {0}: /{1}...", "Indexing {0}: /{1}...");
        t["EngineRefreshingToken"] = ("Memperbarui token akses Google Drive...", "Refreshing Google Drive access token...");
        t["EngineCommitBusyRetryFormat"] = ("Antrean server publik padat, komit akhir otomatis ({0}/{1})...", "Public server queue busy, retrying final commit ({0}/{1})...");
        t["EngineApiBusyRetryFormat"] = ("Jalur API padat, mencoba ulang ({0}/{1})...", "API busy, retrying ({0}/{1})...");
        t["EngineNetReconnectRetryFormat"] = ("Koneksi sempat terputus, melanjutkan otomatis ({0}/{1})...", "Connection interrupted, auto-resuming ({0}/{1})...");
        t["EngineWaitingQuotaSlotFormat"] = ("Menunggu celah kuota Google Drive ({0}/{1})...", "Waiting for Google Drive quota slot ({0}/{1})...");
        t["EngineQuotaExhaustedError"] = ("Batas percobaan komit terlampaui karena antrean kuota project publik Rclone sedang sangat padat. Gunakan OAuth Kustom (credentials.json pribadi) untuk jalur tanpa antrean.", "Commit retry limit exceeded because the shared Rclone public project quota is heavily congested. Use Custom OAuth (personal credentials.json) for a dedicated queue-free lane.");

        // Flight Map Page ("Peta Penerbangan")
        t["FlightMapTitle"] = ("Peta Penerbangan", "Flight Map");
        t["FlightMapFilterAll"] = ("Semua", "All");
        t["FlightMapFilterCloud"] = ("Cloud", "Cloud");
        t["FlightMapFilterMemoryCard"] = ("Kartu Memori", "Memory Card");
        t["FlightMapLayerSatellite"] = ("Satelit", "Satellite");
        t["FlightMapLayerStreet"] = ("Peta Jalan", "Street");
        t["FlightMapTooltipSwitchLayer"] = ("Ganti Tampilan Peta (Satelit / Peta Jalan)", "Switch Map Layer (Satellite / Street)");
        t["FlightMapTooltipFitAll"] = ("Pusatkan & tampilkan semua penerbangan", "Center & fit all flights");
        t["FlightMapTooltipToggleList"] = ("Tampilkan / sembunyikan daftar penerbangan", "Show / hide flight list");
        t["FlightMapTooltipZoomIn"] = ("Perbesar Zoom (+)", "Zoom In (+)");
        t["FlightMapTooltipZoomOut"] = ("Perkecil Zoom (-)", "Zoom Out (-)");
        t["FlightMapListHeader"] = ("Daftar Penerbangan", "Flight List");
        t["FlightMapStatsFormat"] = ("{0} titik  •  {1} footage", "{0} points  •  {1} clips");
        t["FlightMapSingleClipStatsFormat"] = ("{0} footage terpetakan", "{0} mapped clips");
        t["FlightMapLoadingTrajectory"] = ("Memuat lintasan penerbangan...", "Loading flight path...");
        t["FlightMapIndexingGps"] = ("Memuat koordinat penerbangan dari Cloud & Kartu Memori...", "Loading flight GPS coordinates from Cloud & Memory Card...");
        t["FlightMapNoTrajectoryNote"] = ("Titik lokasi GPS (tanpa data lintasan .SRT)", "GPS location point (no .SRT path data)");
        t["FlightMapHoverPointLabel"] = ("Posisi Hover", "Hover Point");
        t["FlightMapPathLengthFormat"] = ("Lintasan {0}", "Path {0}");
        t["FlightMapMaxAltFormat"] = ("Maks {0:0} m", "Max {0:0} m");
        t["FlightMapBtnPlayFootage"] = ("Putar Footage", "Play Footage");
        t["FlightMapBtnFocusPath"] = ("Fokus Lintasan", "Focus Path");
        t["FlightMapBtnZoomCluster"] = ("Perbesar Area", "Zoom Into Area");
        t["FlightMapClusterCountFormat"] = ("{0} footage terkait", "{0} related clips");
        t["FlightMapClusterLoadedMoreFormat"] = ("Menampilkan {0} dari {1} • Gulir untuk muat lainnya", "Showing {0} of {1} • Scroll to load more");
        t["FlightMapHoverHint"] = ("Arahkan mouse ke titik untuk melihat animasi lintasan & footage terkait", "Hover over any point to preview animated flight path & related footage");
        t["FlightMapPinnedHint"] = ("Titik disematkan • Klik latar peta untuk melepas", "Point pinned • Click map background to unpin");
        t["FlightMapLegendSynced"] = ("SD + Cloud", "SD + Cloud");
        t["FlightMapLegendCloud"] = ("Cloud", "Cloud");
        t["FlightMapLegendLocal"] = ("Kartu Memori", "Memory Card");
        t["FlightMapEmptyTitle"] = ("Belum Ada Data Peta Penerbangan", "No Flight Map Data Yet");
        t["FlightMapEmptyDesc"] = ("Peta penerbangan menampilkan titik lepas landas & lintasan dari footage linimasa yang memiliki telemetri GPS (.SRT) di Cloud maupun di Kartu Memori.", "The flight map displays takeoff points and flight paths from timeline footage with GPS telemetry (.SRT) stored in the Cloud or on a Memory Card.");
        t["FlightMapEmptyFilteredTitle"] = ("Tidak Ada Penerbangan yang Cocok", "No Matching Flights");
        t["FlightMapEmptyFilteredDesc"] = ("Ubah filter sumber atau kata kunci pencarian untuk melihat penerbangan lainnya di peta.", "Adjust the source filter or search query to view other flights on the map.");
        t["FlightMapBtnShowAllSources"] = ("Tampilkan Semua Sumber", "Show All Sources");
        t["FlightMapUnknownLocation"] = ("Lokasi Penerbangan", "Flight Location");
        t["FlightMapReplayPathTip"] = ("Putar ulang animasi lintasan", "Replay flight path animation");
        t["FlightMapOpenMediaTip"] = ("Klik untuk memutar footage", "Click to play footage");
        t["FlightMapHoverRowHint"] = ("Arahkan ke klip untuk menyorot lintasan, klik untuk memutar", "Hover a clip to spotlight its path, click to play");
        t["FlightMapTooltipMoveCard"] = ("Pindahkan posisi jendela footage agar tidak menutupi lintasan (atau geser kartu)", "Switch footage card position to clear flight path (or drag card)");
    }
}
