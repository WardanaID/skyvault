using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SkyVault.Core.Localization;

public sealed class LocalizationService : ObservableObject
{
    public static LocalizationService Instance { get; } = new();

    private static readonly CultureInfo IdCulture = new("id-ID");
    private static readonly CultureInfo EnCulture = new("en-US");

    private string _languageCode = "id-ID";

    private static readonly Dictionary<string, (string Id, string En)> Translations = new(StringComparer.OrdinalIgnoreCase)
    {
        // Navigation & App Shell
        ["AppName"] = ("SkyVault", "SkyVault"),
        ["NavTimeline"] = ("Linimasa", "Timeline"),
        ["NavFavorites"] = ("Favorit", "Favorites"),
        ["NavFlightMap"] = ("Peta Penerbangan", "Flight Map"),
        ["NavSources"] = ("Sumber & Kartu SD", "Sources & SD Cards"),
        ["NavTransfers"] = ("Antrean Sinkronisasi", "Sync Queue"),
        ["NavDriveExplorer"] = ("Manajer File Drive", "Drive File Explorer"),
        ["NavAccounts"] = ("Akun Google Drive", "Google Drive Accounts"),
        ["NavSettings"] = ("Pengaturan", "Settings"),

        ["SearchPlaceholder"] = ("Cari tanggal, lokasi, tag, DJI_0042, atau akun...", "Search date, location, tag, DJI_0042, or account..."),
        ["ActiveUploadTarget"] = ("TARGET UPLOAD AKTIF", "ACTIVE UPLOAD TARGET"),
        ["StagingBuffer"] = ("BUFFER STAGING PC", "PC STAGING BUFFER"),
        ["NoDriveAccountShort"] = ("Belum ada akun Drive", "No Drive account"),
        ["ConnectGoogleDrive"] = ("Hubungkan Google Drive", "Connect Google Drive"),
        ["UpdateAvailablePill"] = ("Pembaruan Tersedia", "Update Available"),
        ["UpdateVersionPillFormat"] = ("Pembaruan v{0}", "Update v{0}"),
        ["UpdateAvailableToastFormat"] = ("Versi baru SkyVault v{0} tersedia! Klik tombol Pembaruan di kanan atas untuk memasang otomatis.", "New version SkyVault v{0} is available! Click the Update button at the top right to install automatically."),
        ["SingleInstanceAlreadyRunningToast"] = ("SkyVault sudah berjalan — mengembalikan jendela yang aktif.", "SkyVault is already running — restoring the active window."),

        ["BtnOpenFolder"] = ("Buka Folder", "Open Folder"),
        ["TooltipOpenDestFolder"] = ("Buka Direktori Tujuan di File Explorer", "Open Destination Folder in File Explorer"),
        ["TooltipCancelCopy"] = ("Batalkan Penyalinan", "Cancel Copy"),
        ["TooltipClosePanel"] = ("Tutup Panel", "Close Panel"),
        ["TooltipPauseResumeUpload"] = ("Jeda / Lanjutkan Upload", "Pause / Resume Upload"),
        ["TooltipMinimize"] = ("Kecilkan (Minimize)", "Minimize"),
        ["TooltipOpenCopyErrorLog"] = ("Buka & salin log error lengkap", "Open & copy full error log"),
        ["BtnErrorLogShort"] = ("Log Error", "Error Log"),
        ["BtnRetry"] = ("Coba Lagi", "Retry"),
        ["LinkQueueDetails"] = ("Detail Antrean", "Queue Details"),
        ["TooltipExpandUploadCard"] = ("Klik untuk memperbesar kartu progres upload", "Click to expand upload progress card"),
        ["TooltipDismissNotification"] = ("Tutup Notifikasi", "Dismiss Notification"),
        ["Cancel"] = ("Batal", "Cancel"),
        ["Close"] = ("Tutup", "Close"),
        ["Refresh"] = ("Segarkan", "Refresh"),

        ["CloseWarnTitle"] = ("Peringatan: Transfer Sedang Berjalan", "Warning: Active Transfer in Progress"),
        ["CloseWarnUploadBodyFormat"] = ("Saat ini SkyVault masih meng-upload {0} klip footage ke Google Drive ({1}).\n\nMenutup penuh aplikasi sekarang akan menghentikan proses transfer yang sedang berjalan.", "SkyVault is currently uploading {0} footage clip(s) to Google Drive ({1}).\n\nClosing the application completely will interrupt the active transfer."),
        ["CloseWarnCopyBodyFormat"] = ("Saat ini SkyVault masih menjalankan proses penyalinan / pengunduhan file ({0}).\n\nMenutup penuh aplikasi sekarang akan menghentikan proses tersebut.", "SkyVault is currently copying / downloading files ({0}).\n\nClosing the application completely will interrupt this operation."),
        ["CloseWarnUploadStatusFormat"] = ("Saat ini SkyVault masih meng-upload {0} klip footage ke Google Drive ({1}).", "SkyVault is currently uploading {0} footage clip(s) to Google Drive ({1})."),
        ["CloseWarnCopyStatusFormat"] = ("Saat ini SkyVault masih menjalankan proses penyalinan / pengunduhan file ({0}).", "SkyVault is currently copying / downloading files ({0})."),
        ["CloseWarnUploadConsequence"] = ("Menutup penuh aplikasi sekarang akan menghentikan proses transfer yang sedang berjalan.", "Closing the application completely will interrupt the active transfer."),
        ["CloseWarnCopyConsequence"] = ("Menutup penuh aplikasi sekarang akan menghentikan proses penyalinan / pengunduhan yang sedang berjalan.", "Closing the application completely will interrupt the active copy or download operation."),
        ["CloseWarnBtnTray"] = ("Sembunyikan ke System Tray (Tetap Jalan)", "Minimize to System Tray (Keep Running)"),
        ["CloseWarnBtnExit"] = ("Hentikan & Keluar", "Stop & Exit"),
        ["CloseWarnBtnStay"] = ("Tetap di SkyVault", "Stay in SkyVault"),
        ["TrayRunningTitle"] = ("SkyVault Berjalan di System Tray", "SkyVault Running in System Tray"),
        ["TrayRunningBody"] = ("Proses upload footage ke Google Drive tetap dilanjutkan dengan aman di latar belakang.", "Footage uploads to Google Drive will safely continue in the background."),

        // System Tray & Global Notifications
        ["TrayReady"] = ("SkyVault Siap", "SkyVault Ready"),
        ["TrayOpenGallery"] = ("Buka Galeri SkyVault", "Open SkyVault Gallery"),
        ["TrayResumeSync"] = ("Lanjutkan Sinkronisasi", "Resume Sync"),
        ["TrayPauseSync"] = ("Jeda Sementara Sinkronisasi", "Pause Sync"),
        ["TrayExitFull"] = ("Keluar Sepenuhnya", "Exit Completely"),
        ["TraySyncPausedStatus"] = ("SkyVault - Sinkronisasi Dijeda", "SkyVault - Sync Paused"),
        ["TraySyncAllDoneStatus"] = ("SkyVault - Seluruh Sinkronisasi Selesai", "SkyVault - All Syncs Completed"),
        ["TraySyncDoneTitle"] = ("Sinkronisasi Google Drive Selesai", "Google Drive Sync Completed"),
        ["TraySyncDoneBodyFormat"] = ("Seluruh {0} klip footage telah ter-upload dan terverifikasi MD5 100%.", "All {0} footage clip(s) have been uploaded and 100% MD5 verified."),
        ["TrayQuickOffloadDoneTitle"] = ("Quick Offload Selesai - Kartu Memori Aman Dilepas", "Quick Offload Complete - Safe to Eject Card"),
        ["TrayQuickOffloadDoneBodyFormat"] = ("Seluruh {0} klip baru telah disalin ke PC dan sedang di-upload ke Google Drive.", "All {0} new clip(s) have been copied to your PC and are uploading to Google Drive."),
        ["SdDetectedTitle"] = ("Kartu Memori Drone Terdeteksi", "Drone Memory Card Detected"),
        ["SdDetectedBodyFormat"] = ("{0}: {1} klip belum di-upload, {2} sudah aman di Cloud.", "{0}: {1} clip(s) not uploaded, {2} backed up in Cloud."),
        ["UiErrorToastFormat"] = ("Terjadi kendala antarmuka (tersimpan di Log Error): {0}", "A UI error occurred (saved to Error Log): {0}"),

        // Timeline & Filters
        ["FilterAll"] = ("Semua", "All"),
        ["FilterPending"] = ("Belum Di-upload", "Not Uploaded"),
        ["FilterSynced"] = ("Sudah di Cloud", "Backed Up in Cloud"),
        ["FilterOnSd"] = ("Di Kartu Memori", "On Memory Card"),

        ["MediaAll"] = ("Semua Media", "All Media"),
        ["MediaVideo"] = ("Video (.MP4 / .MOV)", "Videos (.MP4 / .MOV)"),
        ["MediaPhoto"] = ("Foto & RAW (.JPG / .DNG)", "Photos & RAW (.JPG / .DNG)"),
        ["AccountAll"] = ("Semua Akun Drive", "All Drive Accounts"),

        ["LabelPendingColon"] = ("Belum Upload: ", "Not Uploaded: "),
        ["LabelSyncedColon"] = ("Sudah di Cloud: ", "Backed Up in Cloud: "),
        ["SessionLabelPlaceholder"] = ("Label sesi/lokasi (mis. Pantai Melasti)", "Session/location label (e.g. Melasti Beach)"),
        ["BtnSyncNew"] = ("Sync Klip Baru", "Sync New Clips"),
        ["BtnQuickOffload"] = ("Quick Offload ke PC", "Quick Offload to PC"),
        ["BtnUploadToDrive"] = ("Upload ke Drive", "Upload to Drive"),
        ["BtnQuickOffloadShort"] = ("Quick Offload PC", "Quick Offload PC"),
        ["BtnCopyTo"] = ("Salin ke", "Copy to"),
        ["CopyToDialogTitle"] = ("Pilih Direktori Tujuan Penyalinan", "Select Destination Folder"),
        ["PickLocalFootageFolderTitle"] = ("Pilih Folder Footage Drone Lokal", "Select Local Drone Footage Folder"),
        ["PickStagingFolderTitle"] = ("Pilih Folder Buffer Staging PC", "Select PC Staging Buffer Folder"),
        ["PickFolderDefaultTitle"] = ("Pilih Folder", "Select Folder"),
        ["FileFilterAllFiles"] = ("Semua File (*.*)", "All Files (*.*)"),
        ["FileFilterDroneMedia"] = ("Media Drone (*.mp4;*.mov;*.jpg;*.dng;*.srt)", "Drone Media (*.mp4;*.mov;*.jpg;*.dng;*.srt)"),
        ["FileFilterJson"] = ("Kredensial JSON (*.json)", "JSON Credentials (*.json)"),
        ["BtnFreeUpSpace"] = ("Kosongkan Ruang", "Free Up Space"),
        ["BtnFreeUpSafeSpace"] = ("Kosongkan Ruang Aman", "Free Up Safe Space"),
        ["BtnSelectAllGroup"] = ("Pilih Satu Hari", "Select Day"),
        ["TooltipRescan"] = ("Pindai Ulang", "Rescan"),
        ["TimelineScrubberTooltip"] = ("Geser atau klik untuk navigasi cepat ke tanggal footage", "Drag or click to quickly navigate to a footage date"),
        ["SelectedSummaryFormat"] = ("{0} dipilih ({1})", "{0} selected ({1})"),

        ["BadgeLocalOnly"] = ("Belum Upload", "Not Uploaded"),
        ["BadgeSyncedBoth"] = ("Aman (SD + Cloud)", "Safe (SD + Cloud)"),
        ["BadgeCloudOnly"] = ("Tersimpan di Cloud", "Saved in Cloud"),
        ["BadgeStaging"] = ("Menyalin ke PC", "Offloading to PC"),
        ["BadgeUploading"] = ("Meng-upload", "Uploading"),
        ["BadgePaused"] = ("Dijeda", "Paused"),
        ["BadgeError"] = ("Perlu Perhatian", "Needs Attention"),

        ["EmptyTimelineTitle"] = ("Belum Ada Footage Terindeks", "No Footage Indexed Yet"),
        ["EmptyTimelineDesc"] = ("Colokkan kartu memori drone, tambahkan folder lokal di menu Sumber, atau hubungkan akun Google Drive untuk melihat linimasa terpadu.", "Insert a drone memory card, add a local folder in Sources, or connect a Google Drive account to view your unified timeline."),

        ["SyncIconTipCloudOnlyFormat"] = ("Tersimpan di Google Drive{0}", "Saved in Google Drive{0}"),
        ["SyncIconTipSyncedSdFormat"] = ("Sudah di-upload ke Google Drive{0} & masih ada di Kartu Memori", "Uploaded to Google Drive{0} & still on Memory Card"),
        ["SyncIconTipSyncedPcFormat"] = ("Sudah di-upload ke Google Drive{0} & tersimpan di PC", "Uploaded to Google Drive{0} & stored on PC"),
        ["SyncIconTipLocalSd"] = ("Belum di-upload (Hanya di Kartu Memori)", "Not uploaded (Memory Card only)"),
        ["SyncIconTipLocalPc"] = ("Belum di-upload (Hanya di PC)", "Not uploaded (PC only)"),
        ["SyncIconTipSyncing"] = ("Sedang disinkronkan ke Google Drive", "Syncing to Google Drive"),
        ["SyncIconTipPaused"] = ("Sinkronisasi dijeda", "Sync paused"),
        ["SyncIconTipError"] = ("Gagal sinkronisasi — buka antrean untuk detail", "Sync failed — open queue for details"),

        // Media Viewer Overlay
        ["ViewerBack"] = ("Kembali ke Linimasa", "Back to Timeline"),
        ["ViewerBackShort"] = ("Kembali", "Back"),
        ["ViewerSourceProxy"] = ("Proxy Cepat (.LRF)", "Fast Proxy (.LRF)"),
        ["ViewerSourceOriginal"] = ("Resolusi Asli", "Original Resolution"),
        ["ViewerQualityTooltip"] = ("Pilih Kualitas Pemutaran / Streaming Cloud", "Select Playback / Cloud Streaming Quality"),
        ["ViewerHudToggle"] = ("HUD Telemetri", "Telemetry HUD"),
        ["ViewerOpenDrive"] = ("Buka di Google Drive", "Open in Google Drive"),
        ["ViewerOpenDriveShort"] = ("Buka di Drive", "Open in Drive"),
        ["ViewerInfoTooltip"] = ("Detail & Checksum", "Details & Checksum"),
        ["ViewerConnectingStream"] = ("Menghubungkan stream langsung dari Google Drive...", "Connecting direct stream from Google Drive..."),
        ["ViewerPrevTooltip"] = ("Media Sebelumnya (Panah Kiri)", "Previous Media (Left Arrow)"),
        ["ViewerNextTooltip"] = ("Media Berikutnya (Panah Kanan)", "Next Media (Right Arrow)"),
        ["ViewerDetailsHeader"] = ("DETAIL & VERIFIKASI INTEGRITAS", "INTEGRITY & FILE DETAILS"),
        ["ViewerMediaInfoHeader"] = ("Informasi Media", "Media Information"),
        ["ViewerStorageLocationHeader"] = ("Lokasi Penyimpanan", "Storage Locations"),
        ["ViewerMd5Header"] = ("Sidik Jari MD5 Checksum", "MD5 Checksum Fingerprint"),
        ["ViewerChecksumMatch"] = ("MD5 Checksum Cocok 100%", "100% MD5 Checksum Verified"),
        ["ViewerSafeInAccountFormat"] = ("Aman di {0}", "Backed up in {0}"),
        ["ViewerStatusSynced"] = ("Tersinkron", "Synced"),
        ["ViewerStatusSyncedTipFormat"] = ("Tersinkron di {0}", "Synced in {0}"),
        ["ViewerFavoriteAdd"] = ("Tambahkan ke Favorit", "Add to Favorites"),
        ["ViewerFavoriteActive"] = ("Difavoritkan", "Favorited"),
        ["ViewerFavoriteRemoveTip"] = ("Hapus dari Favorit", "Remove from Favorites"),
        ["ViewerTagsSectionHeader"] = ("Favorit & Tag", "Favorites & Tags"),
        ["ViewerTagsLabel"] = ("Tag", "Tags"),
        ["ViewerTagPlaceholder"] = ("Ketik tag custom atau pilih...", "Type custom tag or pick..."),
        ["ViewerTagAddTooltip"] = ("Tambahkan tag", "Add tag"),
        ["ViewerTagButtonTooltip"] = ("Kelola Tag Footage", "Manage Footage Tags"),
        ["ViewerTagEmptyHint"] = ("Belum ada tag. Ketik tag custom atau pilih dari daftar.", "No tags yet. Type a custom tag or pick from suggestions."),
        ["ViewerTagRemoveTooltip"] = ("Hapus tag", "Remove tag"),
        ["ViewerTagFlyoutTitle"] = ("Tag Footage", "Footage Tags"),

        // Favorites & Tags Page
        ["FavoritesPageTitle"] = ("Favorit & Tag", "Favorites & Tags"),
        ["FavoritesFilterAllLabeled"] = ("Semua Berlabel", "All Labeled"),
        ["FavoritesFilterOnlyFavorites"] = ("Favorit", "Favorites"),
        ["FavoritesFilterOnlyTagged"] = ("Dengan Tag", "Tagged"),
        ["FavoritesAllTagsPill"] = ("Semua Tag", "All Tags"),
        ["FavoritesStatsFormat"] = ("{0} footage berlabel  •  {1} favorit  •  {2} tag", "{0} labeled clips  •  {1} favorites  •  {2} tags"),
        ["FavoritesEmptyTitle"] = ("Belum Ada Footage Favorit atau Bertag", "No Favorited or Tagged Footage Yet"),
        ["FavoritesEmptyDesc"] = ("Buka footage di pemutar media lalu klik tombol Favorit atau tambahkan Tag di samping judul maupun pada sidebar detail footage.", "Open any footage in the media viewer and click the Favorite button or add Tags beside the title or in the details sidebar."),
        ["FavoritesEmptyFilteredTitle"] = ("Tidak Ada Footage yang Cocok", "No Matching Footage"),
        ["FavoritesEmptyFilteredDesc"] = ("Ubah filter label, tag, jenis media, atau kata kunci pencarian untuk melihat footage lainnya.", "Adjust the label filter, tag, media type, or search query to view other footage."),
        ["FavoritesBtnOpenTimeline"] = ("Buka Linimasa", "Open Timeline"),
        ["FavoritesBtnResetFilter"] = ("Reset Filter", "Reset Filters"),
        ["ToastFavoriteAdded"] = ("Ditambahkan ke Favorit.", "Added to Favorites."),
        ["ToastFavoriteRemoved"] = ("Dihapus dari Favorit.", "Removed from Favorites."),
        ["ToastTagAddedFormat"] = ("Tag '{0}' ditambahkan.", "Tag '{0}' added."),
        ["ToastTagRemovedFormat"] = ("Tag '{0}' dihapus.", "Tag '{0}' removed."),
        ["ViewerCapturedPrefix"] = ("Diambil", "Captured"),
        ["ViewerLocationPrefix"] = ("Lokasi", "Location"),
        ["ViewerNotOnSdStreamCloud"] = ("Tidak ada di kartu memori (Diputar langsung dari Cloud)", "Not on memory card (Streaming directly from Cloud)"),
        ["ViewerNotUploadedYet"] = ("Belum di-upload ke Google Drive", "Not uploaded to Google Drive yet"),
        ["ViewerLocalMd5Label"] = ("Lokal", "Local"),
        ["ViewerComputedOnSync"] = ("Dihitung saat sync", "Computed during sync"),
        ["ViewerQualityLocalProxy"] = ("Proxy Cepat (.LRF / .LRV)", "Fast Proxy (.LRF / .LRV)"),
        ["ViewerQualityLocalOrig"] = ("Resolusi Asli (.MP4 / .MOV)", "Original Resolution (.MP4 / .MOV)"),
        ["ViewerQualityStreamAuto"] = ("Stream: Otomatis (Adaptif)", "Stream: Auto (Adaptive)"),
        ["ViewerQualityStreamSaver"] = ("Stream: Hemat Data (-95%)", "Stream: Data Saver (-95%)"),
        ["ViewerQualityStreamStandard"] = ("Stream: Standar (Buffer Ekstra)", "Stream: Standard (Extra Buffer)"),
        ["ViewerQualityStreamOriginal"] = ("Stream: Asli (Raw 2.7K / 4K)", "Stream: Original (Raw 2.7K / 4K)"),
        ["ViewerLoadingFullPhoto"] = ("Memuat foto resolusi penuh dari Google Drive...", "Loading full-resolution photo from Google Drive..."),
        ["ViewerSourceAccountDisconnected"] = ("Akun Google Drive sumber tidak terhubung.", "Source Google Drive account is not connected."),
        ["ViewerDriveIdNotSynced"] = ("ID berkas Google Drive belum tersinkron penuh — silakan klik Sinkronkan Indeks di menu Akun.", "Google Drive file ID is not fully synced — click Sync Cloud Index in Accounts."),
        ["ViewerConnectingAccountStreamFormat"] = ("Menghubungkan stream dari Google Drive ({0})...", "Connecting stream from Google Drive ({0})..."),
        ["ViewerPlayingCloudProxyFormat"] = ("Memutar Proxy Ringan Cloud ({0})...", "Playing Lightweight Cloud Proxy ({0})..."),
        ["ViewerMeasuringNetSpeed"] = ("Mengukur kecepatan jaringan & menyiapkan buffer Cloud...", "Measuring network speed & preparing Cloud buffer..."),
        ["ViewerPreparingAdaptiveBufferFormat"] = ("Menyiapkan buffer adaptif... {0}%", "Preparing adaptive buffer... {0}%"),
        ["ViewerAutoDataSaverReasonFormat"] = ("Koneksi ({0}/s) di bawah bitrate asli — Mode Hemat Data Aktif", "Connection ({0}/s) below native bitrate — Data Saver Mode Active"),
        ["ViewerLoadingSmoothBufferFormat"] = ("Memuat buffer halus ({0})... {1}%", "Loading smooth buffer ({0})... {1}%"),
        ["ViewerStreamingOriginalFormat"] = ("Streaming kualitas asli ({0}) dari Google Drive...", "Streaming original quality ({0}) from Google Drive..."),
        ["ViewerStreamErrorFormat"] = ("Gagal menyiapkan stream Cloud: {0}", "Failed to prepare Cloud stream: {0}"),
        ["ViewerPreparingDataSaver"] = ("Menyiapkan stream Hemat Data (-95% kuota)...", "Preparing Data Saver stream (-95% data)..."),
        ["ViewerDataSaverActiveFormat"] = ("Mode Hemat Data Aktif ({0} vs {1}, hemat {2}%)", "Data Saver Mode Active ({0} vs {1}, saves {2}%)"),
        ["ViewerGpsUnavailable"] = ("GPS: Tidak tersedia", "GPS: Unavailable"),

        // Sources Page & Models
        ["SourcesHeader"] = ("Sumber Footage & Kartu Memori", "Footage Sources & Memory Cards"),
        ["SourcesRescan"] = ("Pindai Ulang Semua", "Rescan All Sources"),
        ["SourcesRemovableSection"] = ("PERANGKAT KARTU MEMORI / USB TERDETEKSI", "DETECTED MEMORY CARDS & USB DRIVES"),
        ["SourcesNoSdCard"] = ("Tidak ada kartu memori terdeteksi. Colokkan SD Card / MicroSD drone untuk pemindaian otomatis.", "No memory card detected. Insert a drone SD / MicroSD card for automatic scanning."),
        ["SourcesStagingSection"] = ("BUFFER STAGING PC (QUICK OFFLOAD - CABUT SD CEPAT)", "PC STAGING BUFFER (QUICK OFFLOAD - FAST EJECT)"),
        ["SourcesActiveBufferColon"] = ("Antrean Buffer Aktif: ", "Active Buffer Queue: "),
        ["SourcesWatchedSection"] = ("FOLDER LOKAL PANTAUAN", "WATCHED LOCAL FOLDERS"),
        ["SourcesAddFolder"] = ("Tambah Folder Lokal", "Add Local Folder"),
        ["SourcesChangeStaging"] = ("Ubah Folder Buffer", "Change Buffer Folder"),
        ["SourcesAutoCleanStaging"] = ("Hapus otomatis salinan di Staging PC segera setelah MD5 Google Drive terverifikasi cocok", "Automatically clean PC staging copy once Google Drive MD5 checksum matches"),
        ["SourcesRemoveWatchedTip"] = ("Hapus dari daftar pantauan", "Remove from watched folders"),
        ["WatchedFolderSummaryFormat"] = ("{0} klip ({1} di Cloud, {2} belum upload)", "{0} clips ({1} in Cloud, {2} not uploaded)"),
        ["RemovableDriveDefaultFormat"] = ("Drive Lepasan ({0})", "Removable Drive ({0})"),
        ["FileCountSizeFormat"] = ("{0} file ({1})", "{0} files ({1})"),
        ["FileCountSizeSingleFormat"] = ("{0} file ({1})", "{0} file ({1})"),

        // Transfers / Sync Queue Page & Floating Widgets
        ["TransfersHeader"] = ("Antrean Sinkronisasi Cloud", "Cloud Sync Queue"),
        ["TransfersActiveSpeedLabel"] = ("KECEPATAN UPLOAD AKTIF", "ACTIVE UPLOAD SPEED"),
        ["TransfersQueueProgressLabel"] = ("PROGRESS ANTREAN", "QUEUE PROGRESS"),
        ["TransfersEtaLabel"] = ("ESTIMASI SELESAI", "ESTIMATED COMPLETION"),
        ["TransfersPauseAll"] = ("Jeda Semua", "Pause All"),
        ["TransfersResumeAll"] = ("Lanjutkan Semua", "Resume All"),
        ["TransfersClearDone"] = ("Bersihkan Riwayat Selesai", "Clear Completed"),
        ["TransfersRetryAllFailed"] = ("Coba Lagi Semua Gagal", "Retry All Failed"),
        ["TransfersDiagBtn"] = ("Log Error & Diagnostik", "Error & Diagnostic Logs"),
        ["TransfersDiagTip"] = ("Lihat dan salin catatan lengkap error & retry Google Drive", "View and copy full Google Drive error & retry logs"),
        ["TransfersSpeedLimit"] = ("Batas Kecepatan", "Speed Limit"),
        ["SpeedUnlimited"] = ("Tanpa Batas", "Unlimited"),
        ["TransfersTabActive"] = ("Sedang Berjalan & Antrean", "Running & Queued"),
        ["TransfersTabCompleted"] = ("Selesai & Terverifikasi MD5", "Completed & MD5 Verified"),
        ["TransfersTabFailed"] = ("Gagal", "Failed"),
        ["BtnCopyError"] = ("Salin Error", "Copy Error"),
        ["TooltipCopyJobError"] = ("Salin detail lengkap error ke Clipboard", "Copy full error details to Clipboard"),
        ["TooltipRetryJob"] = ("Coba upload ulang file ini", "Retry uploading this file"),
        ["TooltipCancelJob"] = ("Batalkan / Hapus dari antrean", "Cancel / Remove from queue"),
        ["LinkViewFullLog"] = ("Lihat Log Lengkap", "View Full Log"),

        // Queue / Scan / Copy Live Telemetry Strings
        ["ScanSourcesStatus"] = ("Memindai sumber footage...", "Scanning footage sources..."),
        ["ScanVerifyDuplicatesFormat"] = ("Memverifikasi MD5 kandidat duplikat ({0} file)...", "Verifying MD5 of duplicate candidates ({0} files)..."),
        ["ScanVerifyProgressFormat"] = ("Memverifikasi MD5 ({0}/{1}): {2}", "Verifying MD5 ({0}/{1}): {2}"),
        ["ScanStoppedToastFormat"] = ("Pemindaian terhenti: {0}", "Scan interrupted: {0}"),
        ["NoActiveQueue"] = ("Tidak ada antrean aktif", "No active queue"),
        ["PendingFailedSummaryFormat"] = ("{0} klip tertunda (klik Coba Lagi)", "{0} clip(s) failed (click Retry)"),
        ["QueueDoneSummaryFormat"] = ("Selesai ({0})", "Completed ({0})"),
        ["ActionNeeded"] = ("Perlu tindakan", "Action needed"),
        ["VerifyingMd5Short"] = ("Memverifikasi MD5...", "Verifying MD5..."),
        ["MeasuringSpeed"] = ("Mengukur kecepatan...", "Measuring speed..."),
        ["StatusDone"] = ("Selesai", "Done"),
        ["StatusFailed"] = ("Gagal", "Failed"),
        ["StatusStopped"] = ("Terhenti", "Stopped"),
        ["StatusCancelled"] = ("Dibatalkan", "Cancelled"),
        ["StatusVerified"] = ("Terverifikasi", "Verified"),

        ["UploadWidgetDefaultHeader"] = ("Sinkronisasi Cloud", "Cloud Sync"),
        ["UploadWidgetWaiting"] = ("Menunggu antrean...", "Waiting in queue..."),
        ["StageInQueue"] = ("Dalam antrean", "Queued"),
        ["StageWaitingRetry"] = ("Menunggu giliran ulang...", "Queued for retry..."),
        ["UploadPreparingHeaderFormat"] = ("Menyiapkan upload ({0} klip)", "Preparing upload ({0} clips)"),
        ["Stage1PreparingSession"] = ("Tahap 1/3: Menyiapkan sesi transfer...", "Step 1/3: Preparing transfer session..."),
        ["ElapsedFormat"] = ("Berjalan {0}", "Elapsed {0}"),
        ["TargetEmailFormat"] = ("Target: {0}", "Target: {0}"),
        ["TargetEmailWithSrtFormat"] = ("Target: {0}  |  + Telemetri .SRT", "Target: {0}  |  + .SRT Telemetry"),
        ["ToastConnectAccountFirst"] = ("Hubungkan minimal satu Akun Google Drive terlebih dahulu di menu Akun Google Drive.", "Connect at least one Google Drive account first in Google Drive Accounts."),
        ["ToastAllSelectedAlreadySynced"] = ("Semua klip yang dipilih sudah aman ter-upload di Google Drive.", "All selected clips are already safely backed up on Google Drive."),
        ["StagePausedResumable"] = ("Dijeda (siap dilanjutkan dari segmen terakhir)", "Paused (ready to resume from last segment)"),
        ["UploadPausedHeaderFormat"] = ("Upload Dijeda ({0} tersisa)", "Upload Paused ({0} remaining)"),
        ["StagePausedByUser"] = ("Dijeda sementara oleh pengguna", "Paused by user"),
        ["QuickOffloadHeaderFormat"] = ("Quick Offload ke PC ({0}/{1})", "Quick Offload to PC ({0}/{1})"),
        ["StageCopyingSdToPc"] = ("Menyalin dari kartu memori ke buffer PC...", "Copying from memory card to PC buffer..."),
        ["StageStagedReady"] = ("Tersimpan di buffer PC, siap upload", "Saved in PC buffer, ready to upload"),
        ["ToastQuickOffloadDone"] = ("Quick Offload selesai! Kartu memori sekarang aman untuk dilepas.", "Quick Offload complete! Your memory card is now safe to eject."),
        ["ToastCancelStagedPreservedFormat"] = ("Upload {0} dibatalkan. Salinan staging tetap dilindungi di: {1}", "Upload for {0} cancelled. Staged copy safely preserved at: {1}"),
        ["ErrTargetAccountMissing"] = ("Akun Google Drive tujuan tidak ditemukan.", "Target Google Drive account was not found."),
        ["UploadHeaderProgressFormat"] = ("Meng-upload {0} dari {1} klip", "Uploading {0} of {1} clips"),
        ["Stage1HashingMd5"] = ("Tahap 1/3: Menghitung sidik jari MD5 lokal...", "Step 1/3: Computing local MD5 checksum..."),
        ["Stage1HashingMd5PctFormat"] = ("Tahap 1/3: Menghitung sidik jari MD5 lokal ({0}%)...", "Step 1/3: Computing local MD5 checksum ({0}%)..."),
        ["Stage2ConnectingDrive"] = ("Tahap 2/3: Menghubungkan sesi Google Drive...", "Step 2/3: Connecting Google Drive session..."),
        ["Stage2PreparingResumable"] = ("Tahap 2/3: Menyiapkan sesi Resumable Google Drive...", "Step 2/3: Preparing Google Drive resumable session..."),
        ["Stage2PreparingFolder"] = ("Tahap 2/3: Menyiapkan folder di Google Drive...", "Step 2/3: Preparing folder on Google Drive..."),
        ["Stage2PrefixFormat"] = ("Tahap 2/3: {0}", "Step 2/3: {0}"),
        ["Stage2StreamingChunkFormat"] = ("Tahap 2/3: Streaming ke Google Drive  |  Segmen {0}/{1}", "Step 2/3: Streaming to Google Drive  |  Segment {0}/{1}"),
        ["Stage3UploadingSrt"] = ("Tahap 3/3: Mengunggah file telemetri pendamping (.SRT)...", "Step 3/3: Uploading companion telemetry (.SRT)..."),
        ["Stage3VerifyingMd5"] = ("Tahap 3/3: Memverifikasi sidik jari MD5 di server Google...", "Step 3/3: Verifying MD5 checksum on Google server..."),
        ["Stage3PrefixFormat"] = ("Tahap 3/3: {0}", "Step 3/3: {0}"),
        ["StageCompletedVerified"] = ("Selesai & Terverifikasi MD5 100%", "Completed & 100% MD5 Verified"),
        ["StageVerified100"] = ("Terverifikasi MD5 100%", "100% MD5 Verified"),
        ["StageProcessingTransfer"] = ("Memproses transfer...", "Processing transfer..."),
        ["EtaAlmostDone"] = ("Hampir selesai...", "Almost done..."),
        ["EtaHoursMinutesFormat"] = ("ETA ~{0}j {1}m", "ETA ~{0}h {1}m"),
        ["EtaMinutesSecondsFormat"] = ("ETA ~{0}m {1:D2}d", "ETA ~{0}m {1:D2}s"),
        ["EtaSecondsFormat"] = ("ETA ~{0} dtk", "ETA ~{0}s"),
        ["StageFailedActionHint"] = ("Gagal — klik Salin Error atau Coba Lagi", "Failed — click Copy Error or Retry"),
        ["UploadErrorHeader"] = ("Upload mengalami kendala", "Upload encountered an issue"),
        ["UploadErrorStageHint"] = ("Klik Log Error untuk salin detail atau Coba Lagi", "Click Error Log to copy details or Retry"),
        ["UploadAllFinishedHeaderFormat"] = ("{0} klip selesai di-upload", "{0} clip(s) uploaded"),
        ["UploadAllMd5Matched"] = ("Seluruh sidik jari MD5 cocok 100%", "All MD5 checksums 100% verified"),
        ["UploadSavedSafeInDrive"] = ("Tersimpan aman di Google Drive", "Safely backed up on Google Drive"),

        ["CopyWidgetDefaultHeader"] = ("Salin File", "Copy Files"),
        ["CopyWidgetPreparing"] = ("Menyiapkan penyalinan...", "Preparing file copy..."),
        ["ToastCopyAlreadyRunning"] = ("Proses penyalinan sedang berjalan. Tunggu hingga selesai atau klik Batal.", "A copy operation is already in progress. Wait until it finishes or click Cancel."),
        ["ToastCopyConnectDriveFirst"] = ("Hubungkan akun Google Drive terlebih dahulu untuk mengunduh file yang hanya tersedia di Cloud.", "Connect a Google Drive account first to download Cloud-only files."),
        ["CopyHeaderDownloadAndCopyFormat"] = ("Mengunduh & Menyalin ({0}/{1})", "Downloading & Copying ({0}/{1})"),
        ["CopyHeaderCopyingFormat"] = ("Menyalin ({0}/{1})", "Copying ({0}/{1})"),
        ["CopySpeedPreparing"] = ("Menyiapkan...", "Preparing..."),
        ["CopySpeedDownloading"] = ("Mengunduh...", "Downloading..."),
        ["CopySpeedCopying"] = ("Menyalin...", "Copying..."),
        ["CopyStageConnectingDrive"] = ("Menghubungkan ke Google Drive...", "Connecting to Google Drive..."),
        ["CopyStagePreparingLocal"] = ("Menyiapkan penyalinan file...", "Preparing file copy..."),
        ["CopyDestFormat"] = ("Tujuan: {0}", "Destination: {0}"),
        ["CopyIssuesCountFormat"] = ("{0} kendala", "{0} issue(s)"),
        ["CopyDoneHeaderFormat"] = ("Selesai Disalin ({0} file)", "Copy Complete ({0} files)"),
        ["CopyPartialHeaderFormat"] = ("Disalin ({0} berhasil, {1} gagal)", "Copied ({0} succeeded, {1} failed)"),
        ["CopyDoneStage"] = ("Seluruh salinan file siap di direktori tujuan", "All copied files are ready in the destination folder"),
        ["CopyCancelledHeader"] = ("Penyalinan Dibatalkan", "Copy Cancelled"),
        ["CopyCancelledStage"] = ("Operasi dibatalkan oleh pengguna.", "Operation cancelled by user."),
        ["ToastCopyCancelled"] = ("Proses penyalinan file dibatalkan.", "File copy operation cancelled."),
        ["CopyFailedHeader"] = ("Penyalinan Gagal", "Copy Failed"),
        ["ToastCopyFailedFormat"] = ("Gagal menyalin file: {0}", "Failed to copy files: {0}"),
        ["CopyPartLocalFormat"] = ("{0} disalin", "{0} copied"),
        ["CopyPartCloudFormat"] = ("{0} diunduh dari Cloud & disalin", "{0} downloaded from Cloud & copied"),
        ["CopyPartAlreadyFormat"] = ("{0} sudah ada di tujuan", "{0} already in destination"),
        ["CopyNone"] = ("Tidak ada file yang disalin", "No files were copied"),
        ["CopyResultWithErrorsFormat"] = ("{0} ({1} gagal: {2}).", "{0} ({1} failed: {2})."),
        ["CopyResultSuccessFormat"] = ("Berhasil: {0} ke {1}.", "Success: {0} to {1}."),
        ["ToastJobErrorCopiedFormat"] = ("Detail error {0} berhasil disalin ke Clipboard (siap Ctrl+V).", "Error details for {0} copied to Clipboard (ready to Ctrl+V)."),
        ["ToastDiagCopied"] = ("Log diagnostik berhasil disalin ke Clipboard (siap Ctrl+V).", "Diagnostic log copied to Clipboard (ready to Ctrl+V)."),

        // Drive File Explorer Page
        ["ExplorerSelectAccountPlaceholder"] = ("Pilih Akun Google Drive", "Select Google Drive Account"),
        ["ExplorerMyDrive"] = ("My Drive", "My Drive"),
        ["ExplorerDroneRootBtn"] = ("Folder Utama Drone", "Drone Root Folder"),
        ["ExplorerFilterPlaceholder"] = ("Filter nama di folder ini...", "Filter names in this folder..."),
        ["ExplorerTipUpFolder"] = ("Naik Satu Folder", "Up One Folder"),
        ["ExplorerTipRefresh"] = ("Muat Ulang Folder", "Refresh Folder"),
        ["ExplorerBtnNewFolder"] = ("Folder Baru", "New Folder"),
        ["ExplorerBtnUploadFile"] = ("Upload File", "Upload File"),
        ["ExplorerBtnDownloadPc"] = ("Unduh ke PC", "Download to PC"),
        ["ExplorerBtnRename"] = ("Ganti Nama", "Rename"),
        ["ExplorerBtnDelete"] = ("Hapus", "Delete"),
        ["ExplorerTipOpenWeb"] = ("Buka di Browser Google Drive", "Open in Google Drive Browser"),
        ["ExplorerColName"] = ("NAMA FILE / FOLDER (Klik ganda folder untuk membuka)", "FILE / FOLDER NAME (Double-click folder to open)"),
        ["ExplorerColSize"] = ("UKURAN", "SIZE"),
        ["ExplorerColModified"] = ("TERAKHIR DIUBAH", "LAST MODIFIED"),
        ["ExplorerColMd5"] = ("MD5 CHECKSUM", "MD5 CHECKSUM"),
        ["ExplorerNoAccountTitle"] = ("Belum ada akun Google Drive tertaut", "No Google Drive account linked yet"),
        ["ExplorerNoAccountBtn"] = ("Hubungkan Akun Google Drive", "Connect Google Drive Account"),
        ["ExplorerEmptyFolder"] = ("Folder ini masih kosong.", "This folder is empty."),
        ["ExplorerLoadingFolderFormat"] = ("Memuat isi folder /{0}...", "Loading folder /{0}..."),
        ["ExplorerLoadErrorFormat"] = ("Gagal memuat folder Google Drive: {0}", "Failed to load Google Drive folder: {0}"),
        ["ExplorerNewFolderPlaceholder"] = ("Nama folder baru...", "New folder name..."),
        ["ExplorerNewFolderTitle"] = ("Buat Folder Baru di Google Drive", "Create New Folder in Google Drive"),
        ["ExplorerNewFolderPrimary"] = ("Buat Folder", "Create Folder"),
        ["ExplorerCreatingFolderFormat"] = ("Membuat folder '{0}'...", "Creating folder '{0}'..."),
        ["ExplorerPickUploadFileTitle"] = ("Pilih File untuk Di-upload ke Folder Ini", "Select File to Upload to This Folder"),
        ["ExplorerUploadingInitFormat"] = ("Meng-upload {0} (0%)...", "Uploading {0} (0%)..."),
        ["ExplorerUploadingProgressFormat"] = ("Meng-upload {0}: {1:0}% ({2} / {3}){4}", "Uploading {0}: {1:0}% ({2} / {3}){4}"),
        ["ExplorerUploadDoneToastFormat"] = ("{0} berhasil di-upload ke /{1}.", "{0} uploaded to /{1}."),
        ["ExplorerUploadFailToastFormat"] = ("Upload gagal: {0}", "Upload failed: {0}"),
        ["ExplorerPickDownloadFolderFormat"] = ("Pilih Folder Tujuan Unduh ({0})", "Select Download Folder ({0})"),
        ["ExplorerDownloadingInitFormat"] = ("Mengunduh {0}...", "Downloading {0}..."),
        ["ExplorerDownloadingProgressFormat"] = ("Mengunduh {0}: {1}{2}", "Downloading {0}: {1}{2}"),
        ["ExplorerDownloadDoneToastFormat"] = ("Berhasil mengunduh {0} ke {1}", "Downloaded {0} to {1}"),
        ["ExplorerDownloadFailToastFormat"] = ("Gagal mengunduh: {0}", "Download failed: {0}"),
        ["ExplorerRenameTitle"] = ("Ganti Nama di Google Drive", "Rename in Google Drive"),
        ["ExplorerRenamePrimary"] = ("Simpan Nama", "Save Name"),
        ["ExplorerRenamingFormat"] = ("Mengganti nama ke '{0}'...", "Renaming to '{0}'..."),
        ["ExplorerDeleteTitle"] = ("Konfirmasi Hapus dari Google Drive", "Confirm Delete from Google Drive"),
        ["ExplorerDeleteBodyFormat"] = ("Yakin ingin menghapus '{0}' dari akun {1}?", "Are you sure you want to delete '{0}' from {1}?"),
        ["ExplorerDeletePrimary"] = ("Hapus dari Drive", "Delete from Drive"),
        ["ExplorerDeletingFormat"] = ("Menghapus '{0}'...", "Deleting '{0}'..."),
        ["ExplorerDeletedToastFormat"] = ("'{0}' dihapus dari Google Drive.", "'{0}' deleted from Google Drive."),

        // Accounts Page
        ["AccountsHeader"] = ("Akun Google Drive Multi-Vault", "Multi-Vault Google Drive Accounts"),
        ["AccountsSubtitle"] = ("SkyVault mencocokkan MD5 lintas seluruh akun di bawah agar tidak pernah terjadi upload ganda.", "SkyVault cross-checks MD5 checksums across all connected accounts to prevent duplicate uploads."),
        ["AccountsQuotaLabel"] = ("Penyimpanan Google Drive", "Google Drive Storage"),
        ["QuotaUsedOnly"] = ("{0} digunakan", "{0} used"),
        ["QuotaRemainingShort"] = ("Sisa {0}", "{0} free"),
        ["ProviderOneClickVerified"] = ("Rclone (Alternatif)", "Rclone (Alternative)"),
        ["ProviderCustomOAuth"] = ("credentials.json", "credentials.json"),
        ["BtnOAuthWizard"] = ("Kredensial OAuth", "OAuth Credentials"),
        ["BtnCustomOAuthJson"] = ("Hubungkan via credentials.json", "Connect via credentials.json"),
        ["BtnAddGoogleAccount"] = ("Tambah Akun Google", "Add Google Account"),
        ["BtnConnectOneClick"] = ("Alternatif: Rclone (1-Klik)", "Alternative: Rclone (1-Click)"),
        ["TooltipRcloneAlternative"] = ("Opsi cadangan tanpa credentials.json. Memakai kuota publik bersama sehingga lebih sering mengalami gangguan atau koneksi tidak stabil.", "Backup option without credentials.json. Uses a shared public quota, making it more prone to disruptions or instability."),
        ["AccountsRecommendedBadge"] = ("REKOMENDASI UTAMA", "PRIMARY RECOMMENDATION"),
        ["AccountsBrowserLoginHint"] = ("Selesaikan login pada jendela browser yang terbuka...", "Complete sign-in in the opened browser window..."),
        ["AccountsEmptyTitle"] = ("Hubungkan Google Drive dengan credentials.json", "Connect Google Drive with credentials.json"),
        ["AccountsEmptyRecommendation"] = ("Direkomendasikan untuk semua pengguna: gunakan file credentials.json pribadi kamu sendiri agar koneksi jauh lebih stabil, cepat, dan bebas gangguan antrean bersama. Cukup siapkan sekali (~2 menit) dengan panduan langkah demi langkah dan tombol buka langsung ke tiap halaman Google Cloud.", "Recommended for all users: use your own personal credentials.json for a much faster, more stable connection free from shared-queue disruptions. One-time ~2-minute setup with a beginner-friendly step-by-step guide and direct links to every Google Cloud page."),
        ["AccountsQuickFlowStep1"] = ("1. Buat Project", "1. Create Project"),
        ["AccountsQuickFlowStep2"] = ("2. Aktifkan Drive API", "2. Enable Drive API"),
        ["AccountsQuickFlowStep3"] = ("3. Tambah Test User", "3. Add Test User"),
        ["AccountsQuickFlowStep4"] = ("4. Unduh JSON & Login", "4. Download JSON & Sign In"),
        ["BtnConnectOneClickNoJson"] = ("Alternatif: Login 1-Klik (Rclone)", "Alternative: 1-Click Sign-In (Rclone)"),
        ["BtnUseCustomOAuthFile"] = ("Mulai Setup & Login via credentials.json", "Start Setup & Sign In via credentials.json"),
        ["AccountsRcloneWarningNote"] = ("Catatan: Metode 1-Klik (Rclone) memakai kuota publik bersama sehingga lebih sering mengalami gangguan, antrean padat, dan koneksi kurang stabil. Sebaiknya gunakan credentials.json.", "Note: 1-Click (Rclone) relies on a shared public quota and is more prone to disruptions, queue limits, and unstable connections. Using credentials.json is strongly recommended."),
        ["BtnUpgradeToJson"] = ("Pindah ke credentials.json", "Switch to credentials.json"),
        ["AccountsRcloneUpgradeNotice"] = ("Akun ini memakai Rclone yang lebih rentan gangguan. Klik \"Pindah ke credentials.json\" untuk beralih ke jalur pribadi yang stabil tanpa menghapus data atau indeks.", "This account uses Rclone, which is more prone to disruptions. Click \"Switch to credentials.json\" to upgrade in-place to a stable personal connection without losing files or index."),
        ["BtnSetActiveTarget"] = ("Jadikan Target Upload", "Set Active Target"),
        ["BtnSyncCloudIndex"] = ("Sinkronkan Indeks", "Sync Cloud Index"),
        ["BtnChangeRootFolder"] = ("Ubah Folder Utama", "Change Root Folder"),
        ["BtnRenameFolder"] = ("Ubah Nama Folder", "Rename Folder"),
        ["TooltipDisconnectAccount"] = ("Putuskan akun ini", "Disconnect this account"),
        ["AccountsDroneRootPrefix"] = ("Folder Utama Drone: /", "Drone Root Folder: /"),
        ["AccountsIndexedClipsSuffix"] = (" klip terdata di indeks lokal", " clips in local index"),
        ["AccountsOpeningBrowser"] = ("Membuka browser... Pilih akun Google kamu dan klik Izinkan (Allow).", "Opening browser... Choose your Google account and click Allow."),
        ["ToastAccountConnectedIndexingFormat"] = ("Akun {0} berhasil terhubung! Mengindeks isi Google Drive di latar belakang...", "Account {0} connected! Indexing Google Drive contents in the background..."),
        ["ToastAccountIndexReadyFormat"] = ("Indeks {0} siap ({1} file terdata).", "Index for {0} ready ({1} files indexed)."),
        ["ToastAccountIndexDelayedFormat"] = ("Indeks awal {0} tertunda: {1}", "Initial index for {0} delayed: {1}"),
        ["ToastOneClickLoginFailedFormat"] = ("Login 1-Klik dibatalkan atau gagal: {0}", "1-Click sign-in cancelled or failed: {0}"),
        ["ToastActiveAccountSetFormat"] = ("{0} ditetapkan sebagai target upload aktif.", "{0} set as the active upload target."),
        ["AccountsSyncingIndexFormat"] = ("Menyinkronkan indeks MD5 dari {0}...", "Syncing MD5 index from {0}..."),
        ["ToastIndexSyncDoneFormat"] = ("Sinkronisasi selesai: {0} file terindeks dari {1}.", "Sync complete: {0} files indexed from {1}."),
        ["ToastIndexSyncFailedFormat"] = ("Sinkronisasi indeks gagal: {0}", "Index sync failed: {0}"),
        ["AccountsChangeRootPlaceholder"] = ("Misal: SkyVault Drone Footage", "e.g. SkyVault Drone Footage"),
        ["AccountsChangeRootTitle"] = ("Ubah Folder Utama Drone di Google Drive", "Change Drone Root Folder on Google Drive"),
        ["AccountsChangeRootPrimary"] = ("Simpan & Sinkronkan", "Save & Sync"),
        ["AccountsIndexingFolderFormat"] = ("Mengindeks /{0} pada {1}...", "Indexing /{0} on {1}..."),
        ["ToastRootFolderChangedFormat"] = ("Folder utama diubah ke /{0}.", "Root folder changed to /{0}."),
        ["ToastRootFolderFailedFormat"] = ("Gagal mengatur folder utama: {0}", "Failed to update root folder: {0}"),
        ["ToastAccountDisconnectedFormat"] = ("Akun {0} dilepaskan dari SkyVault.", "Account {0} disconnected from SkyVault."),

        // Settings Page
        ["SettingsHeader"] = ("Pengaturan Aplikasi", "Application Settings"),
        ["SettingsLanguage"] = ("Bahasa Antarmuka", "Interface Language"),
        ["SettingsTheme"] = ("Tema Visual WinUI 3", "WinUI 3 Visual Theme"),
        ["ThemeDark"] = ("Gelap Sinematik (Mica)", "Cinematic Dark (Mica)"),
        ["ThemeLight"] = ("Terang (Light Mica)", "Light (Light Mica)"),
        ["ThemeSystem"] = ("Ikuti Sistem Windows", "Follow Windows System"),
        ["SettingsDisplayScalingSection"] = ("Skala Tampilan & Ukuran Teks", "Display & Text Scaling"),
        ["SettingsUiScaleTitle"] = ("Skala UI (Zoom Antarmuka)", "UI Scaling (Interface Zoom)"),
        ["SettingsUiScaleDesc"] = ("Perkecil atau perbesar seluruh elemen antarmuka dengan langkah 25% (75% – 200%). Pintasan cepat: Ctrl + / Ctrl - / Ctrl 0.", "Scale all interface elements down or up in 25% steps (75% – 200%). Shortcuts: Ctrl + / Ctrl - / Ctrl 0."),
        ["SettingsTextScaleTitle"] = ("Skala Ukuran Teks", "Text Size Scaling"),
        ["SettingsTextScaleDesc"] = ("Perbesar atau perkecil ukuran teks di seluruh halaman, tombol, dan dialog secara terpisah dari skala UI (75% – 200%).", "Adjust text size across all pages, buttons, and dialogs independently from UI scaling (75% – 200%)."),
        ["SettingsScaleResetBtn"] = ("Reset 100%", "Reset 100%"),
        ["SettingsScaleDefaultLabel"] = ("100% (Default)", "100% (Default)"),
        ["SettingsTextScalePreviewTitle"] = ("Pratinjau Ukuran Teks", "Text Size Preview"),
        ["SettingsTextScalePreviewSample"] = ("SkyVault menampilkan galeri drone 4K60, metadata GPS, dan antrean sinkronisasi dengan jelas.", "SkyVault displays your 4K60 drone gallery, GPS metadata, and sync queue clearly."),
        ["TooltipDecreaseUiScale"] = ("Perkecil Skala UI (-25%)", "Decrease UI Scale (-25%)"),
        ["TooltipIncreaseUiScale"] = ("Perbesar Skala UI (+25%)", "Increase UI Scale (+25%)"),
        ["TooltipDecreaseTextScale"] = ("Perkecil Ukuran Teks (-5%)", "Decrease Text Size (-5%)"),
        ["TooltipIncreaseTextScale"] = ("Perbesar Ukuran Teks (+5%)", "Increase Text Size (+5%)"),
        ["TooltipResetScaling"] = ("Kembalikan skala UI & ukuran teks ke 100%", "Reset UI & text scaling to 100%"),
        ["ToastUiScaleChangedFormat"] = ("Skala UI diatur ke {0}%.", "UI Scale set to {0}%."),
        ["ToastScaleReset"] = ("Skala UI dan ukuran teks dikembalikan ke 100%.", "UI and text scaling reset to 100%."),
        ["SettingsCloudQualityTitle"] = ("Kualitas Streaming Cloud Default", "Default Cloud Streaming Quality"),
        ["SettingsCloudQualityDesc"] = ("Otomatis mendeteksi kecepatan internet, atau pilih Hemat Data (-95% kuota) untuk jaringan lambat.", "Automatically detects internet speed, or choose Data Saver (-95% data) for slower networks."),
        ["QualityAuto"] = ("Otomatis (Adaptif Jaringan)", "Auto (Network Adaptive)"),
        ["QualityDataSaver"] = ("Hemat Data (-95% Kuota)", "Data Saver (-95% Data)"),
        ["QualityStandard"] = ("Standar (Buffer Ekstra)", "Standard (Extra Buffer)"),
        ["QualityOriginal"] = ("Asli (Raw 2.7K / 4K)", "Original (Raw 2.7K / 4K)"),
        ["SettingsCompanion"] = ("Aturan File Pendamping Drone", "Drone Companion File Rules"),
        ["SettingsSyncProxy"] = ("Ikut meng-upload file video proxy resolusi rendah (.LRF / .THM) ke Google Drive", "Also upload low-resolution proxy video files (.LRF / .THM) to Google Drive"),
        ["SettingsTray"] = ("Tetap berjalan di System Tray saat jendela ditutup selama ada sinkronisasi aktif", "Keep running in System Tray when window closes during active sync"),
        ["SettingsLiveVerify"] = ("Verifikasi langsung ke server Google Drive sebelum Free Up Space (Wajib Aktif — Perlindungan Anti-Hilang Data)", "Live Google Drive server verification before Free Up Space (Always Enforced — Zero-Data-Loss Guard)"),
        ["SettingsAutoUpdateTitle"] = ("Pembaruan Aplikasi Otomatis (GitHub Releases)", "Automatic Application Updates (GitHub Releases)"),
        ["SettingsCheckUpdateBtn"] = ("Periksa Pembaruan", "Check for Updates"),
        ["SettingsCheckingUpdateBtn"] = ("Memeriksa...", "Checking..."),
        ["SettingsAutoCheckUpdates"] = ("Periksa pembaruan rilis baru secara otomatis saat aplikasi dibuka", "Automatically check for new release updates on startup"),
        ["SettingsChangelogTitle"] = ("Catatan Rilis & Changelog", "Release Notes & Changelog"),
        ["SettingsChangelogLatestTab"] = ("Versi Terbaru", "Latest Version"),
        ["SettingsChangelogFullTab"] = ("Versi Lengkap", "Full History"),
        ["SettingsChangelogOpenFullDialogBtn"] = ("Buka Changelog Lengkap", "Open Full Changelog"),
        ["SettingsChangelogLatestHeaderFormat"] = ("Versi Terbaru: v{0}{1}", "Latest Version: v{0}{1}"),
        ["SettingsChangelogFullHeaderFormat"] = ("Riwayat Lengkap ({0} versi)", "Full Release History ({0} versions)"),
        ["SettingsChangelogLoading"] = ("Memuat catatan rilis...", "Loading release notes..."),
        ["SettingsChangelogRefreshedToast"] = ("Daftar changelog berhasil diperbarui.", "Changelog list refreshed."),
        ["ChangelogDialogTitle"] = ("Changelog Lengkap SkyVault", "SkyVault Full Changelog"),
        ["ChangelogDialogSubtitleFormat"] = ("Riwayat lengkap {0} versi rilis SkyVault (terpasang: v{1})", "Complete history of {0} SkyVault release(s) (installed: v{1})"),
        ["ChangelogInstalledBadge"] = ("Terpasang", "Installed"),
        ["ChangelogLatestBadge"] = ("Terbaru", "Latest"),
        ["ChangelogViewOnGitHub"] = ("Lihat di GitHub", "View on GitHub"),
        ["PostUpdateCardHeaderFormat"] = ("Berhasil Diperbarui ke v{0}", "Successfully Updated to v{0}"),
        ["PostUpdateCardSubtitleFormat"] = ("Pembaruan dari v{0} ke v{1} selesai", "Updated from v{0} to v{1}"),
        ["PostUpdateCardViewFullBtn"] = ("Changelog Lengkap", "Full Changelog"),
        ["PostUpdateCardDismissBtn"] = ("Mengerti", "Got it"),
        ["SettingsDiagTitle"] = ("Log Error & Diagnostik Sistem", "Error Logs & System Diagnostics"),
        ["SettingsDiagDesc"] = ("Seluruh riwayat koneksi API Google Drive, percobaan ulang otomatis (retry), dan detail penuh respons server disimpan secara otomatis agar mudah disalin jika terjadi kendala.", "Complete Google Drive API connection history, automatic retries, and full server response details are saved automatically for easy copying when troubleshooting."),
        ["SettingsCopyErrorLogsBtn"] = ("Salin Semua Log Error", "Copy All Error Logs"),
        ["SettingsOpenFullLogViewerBtn"] = ("Buka Penampil Log Lengkap", "Open Full Log Viewer"),

        // Dialogs: AppUpdateDialog
        ["UpdateDlgTitle"] = ("Pembaruan Aplikasi SkyVault Tersedia", "SkyVault Application Update Available"),
        ["UpdateDlgReleaseNotesLabel"] = ("Catatan Rilis & Perubahan:", "Release Notes & Changelog:"),
        ["UpdateDlgActiveTransferWarn"] = ("Terdapat antrean upload aktif. Memasang pembaruan sekarang akan menjeda antrean sementara dan melanjutkannya setelah aplikasi terbuka kembali.", "Active uploads are in progress. Installing the update now will pause the queue temporarily and resume automatically once SkyVault restarts."),
        ["UpdateDlgInstallBtn"] = ("Unduh & Pasang Otomatis", "Download & Install Automatically"),
        ["UpdateDlgDownloadFromReleaseBtn"] = ("Unduh dari Halaman Rilis", "Download from Release Page"),
        ["UpdateDlgLaterBtn"] = ("Nanti Saja", "Later"),
        ["UpdateDlgPublishedPrefixFormat"] = ("  |  Dirilis {0}", "  |  Released {0}"),
        ["UpdateDlgVersionTransitionFormat"] = ("Terpasang: v{0}  ->  Terbaru: v{1}{2}", "Installed: v{0}  ->  Latest: v{1}{2}"),
        ["UpdateDlgDefaultNotes"] = ("Peningkatan stabilitas, optimasi performa sinkronisasi Google Drive, dan perbaikan antarmuka.", "Stability improvements, Google Drive sync performance optimizations, and UI refinements."),
        ["UpdateDlgApplying"] = ("Memulai pemasangan otomatis & membuka ulang SkyVault...", "Starting automatic installation & restarting SkyVault..."),
        ["UpdateDlgFailedFormat"] = ("Pembaruan gagal: {0}", "Update failed: {0}"),
        ["UpdateWindowTitle"] = ("Pembaruan SkyVault", "SkyVault Updater"),
        ["UpdateWindowHeadlineFormat"] = ("Memperbarui SkyVault ke v{0}", "Updating SkyVault to v{0}"),
        ["UpdateWindowVersionSubtitleFormat"] = ("Versi v{0}  ->  v{1}", "Version v{0}  ->  v{1}"),
        ["UpdateStepDownload"] = ("1. Mengunduh paket pembaruan", "1. Downloading update package"),
        ["UpdateStepVerify"] = ("2. Memverifikasi integritas SHA-256", "2. Verifying SHA-256 integrity"),
        ["UpdateStepInstall"] = ("3. Memasang pembaruan aplikasi", "3. Installing application update"),
        ["UpdateStepRelaunch"] = ("4. Menjalankan ulang SkyVault", "4. Relaunching SkyVault"),
        ["UpdateWindowLaunchingInstaller"] = ("Membuka jendela progres pemasangan...", "Opening installation progress window..."),
        ["UpdateWindowCancelConfirmHint"] = ("Anda dapat membatalkan selama proses pengunduhan berlangsung.", "You can cancel while the download is in progress."),
        ["UpdateWindowCancelled"] = ("Pembaruan dibatalkan oleh pengguna.", "Update cancelled by user."),
        ["UpdateWindowRetryBtn"] = ("Coba Lagi", "Retry"),
        ["UpdateInstallerWaitingExit"] = ("Menutup SkyVault dengan aman sebelum pemasangan...", "Safely closing SkyVault before installation..."),
        ["UpdateInstallerWaitingUac"] = ("Menunggu konfirmasi izin Administrator (UAC)...", "Waiting for Administrator (UAC) confirmation..."),
        ["UpdateInstallerExtracting"] = ("Memasang berkas pembaruan SkyVault...", "Installing SkyVault update files..."),
        ["UpdateInstallerFilePrefix"] = ("Memasang:", "Installing:"),
        ["UpdateInstallerFinalizing"] = ("Menyelesaikan pemasangan dan membuka versi terbaru...", "Finalizing installation and launching latest version..."),
        ["UpdateInstallerRelaunching"] = ("Menjalankan ulang SkyVault versi terbaru...", "Relaunching updated SkyVault..."),
        ["UpdateInstallerCompleted"] = ("Pembaruan selesai! Membuka SkyVault...", "Update complete! Opening SkyVault..."),
        ["UpdateInstallerFailedFormat"] = ("Pemasangan gagal dengan kode keluar {0}.", "Installation failed with exit code {0}."),
        ["UpdateInstallerUacCancelled"] = ("Pemasangan dibatalkan atau izin Administrator ditolak.", "Installation was cancelled or Administrator permission was denied."),
        ["UpdateInstallerReopenBtn"] = ("Buka SkyVault", "Open SkyVault"),

        // Dialogs: DiagnosticsLogDialog
        ["DiagDlgTitle"] = ("Log Error & Diagnostik SkyVault", "SkyVault Error & Diagnostic Logs"),
        ["DiagDlgCopyAllPrimary"] = ("Salin Semua ke Clipboard", "Copy All to Clipboard"),
        ["DiagDlgOpenFolderSecondary"] = ("Buka Lokasi File .log", "Open .log File Location"),
        ["DiagDlgDesc"] = ("Salin log di bawah ini dan tempelkan langsung untuk analisis apabila terjadi kendala koneksi atau API Google Drive.", "Copy the logs below and paste them directly for troubleshooting Google Drive connection or API issues."),
        ["DiagDlgErrorsOnlyCheck"] = ("Hanya tampilkan Error, Peringatan & Retry", "Show Errors, Warnings & Retries only"),
        ["DiagDlgClearSessionBtn"] = ("Bersihkan Sesi", "Clear Session"),
        ["DiagDlgShowAllFilesLink"] = ("Tampilkan Semua File", "Show All Files"),
        ["DiagDlgActiveFilterFormat"] = ("Filter aktif: {0}", "Active filter: {0}"),
        ["DiagDlgCopiedToast"] = ("Log diagnostik lengkap berhasil disalin ke Clipboard (siap Ctrl+V).", "Full diagnostic log copied to Clipboard (ready to Ctrl+V)."),
        ["DiagNoEntriesInSession"] = ("(Belum ada catatan error atau retry pada sesi ini.)", "(No error or retry entries recorded in this session.)"),

        // Dialogs: FreeUpSpaceDialog
        ["FreeUpTitle"] = ("Kosongkan Ruang Kartu Memori", "Free Up Memory Card Space"),
        ["FreeUpSafeNotice"] = ("Hanya file dengan kecocokan 100% Ukuran Byte + MD5 Checksum di Google Drive yang dapat dihapus dari kartu memori.", "Only files with a strict 100% Byte Size + MD5 Checksum match on Google Drive can be removed from the memory card."),
        ["FreeUpConfirm"] = ("Hapus File yang Sudah Aman", "Delete Verified Safe Files"),
        ["FreeUpVerifyLiveCheck"] = ("VERIFIKASI LIVE WAJIB AKTIF: Setiap file akan diverifikasi ulang langsung ke server Google Drive (ukuran, MD5, bukan di Trash) tepat sebelum dihapus.", "MANDATORY LIVE VERIFICATION: Every file is re-verified live against Google Drive (size, MD5, not in Trash) right before deletion."),
        ["FreeUpSummaryHeaderFormat"] = ("Ringkasan Penghapusan ({0} akan dibebaskan):", "Cleanup Summary ({0} to be freed):"),
        ["FreeUpBreakdownFormat"] = ("- {0} Media Utama (.MP4/.MOV/.JPG/.DNG): {1}\n- {2} File Proxy Lokal (.LRF/.THM): {3}\n- {4} File Telemetri (.SRT ter-upload): {5}", "- {0} Primary Media (.MP4/.MOV/.JPG/.DNG): {1}\n- {2} Local Proxy Files (.LRF/.THM): {3}\n- {4} Telemetry Files (uploaded .SRT): {5}"),
        ["FreeUpProtectionNoticeFormat"] = ("PROTEKSI AKTIF: {0} klip ({1}) yang belum ter-upload dikunci otomatis dan TIDAK AKAN tersentuh.", "ACTIVE PROTECTION: {0} unuploaded clip(s) ({1}) are automatically locked and WILL NOT be touched."),
        ["FreeUpCleaningProgressFormat"] = ("Membersihkan ({0}/{1}): {2}", "Cleaning ({0}/{1}): {2}"),
        ["FreeUpDoneToastFormat"] = ("Berhasil mengosongkan {0} ({1} klip aman dihapus dari kartu memori).", "Freed {0} ({1} verified safe clip(s) removed from memory card)."),
        ["FreeUpSkippedSuffixFormat"] = (" {0} file dilewati demi keamanan karena verifikasi server berubah.", " {0} file(s) skipped for safety because live server verification changed."),
        ["FreeUpErrorToastFormat"] = ("Gagal menyelesaikan pembersihan memori: {0}", "Failed to finish freeing up memory card space: {0}"),

        // Dialogs: OAuthSetupWizardDialog
        ["OAuthDlgTitle"] = ("Panduan Login Google Drive (credentials.json)", "Google Drive Login Guide (credentials.json)"),
        ["OAuthDlgPrimaryBtn"] = ("Login & Hubungkan Google Drive", "Sign In & Connect Google Drive"),
        ["OAuthDlgTipBanner"] = ("Rekomendasi Utama — Jalur Pribadi Paling Stabil: Cukup siapkan sekali (~2–3 menit, gratis). Ikuti Langkah 1 sampai 5 di bawah; setiap tombol akan langsung membuka halaman Google Cloud yang tepat di browser kamu.", "Primary Recommendation — Most Stable Personal Lane: Free one-time ~2–3 minute setup. Follow Steps 1 to 5 below; each button opens the exact Google Cloud page directly in your browser."),
        ["OAuthDlgProgressFormat"] = ("{0} dari 5 langkah selesai", "{0} of 5 steps done"),
        ["OAuthDlgAlreadyReadyTitle"] = ("File credentials.json Sudah Tersimpan & Siap Dipakai!", "credentials.json Is Already Saved & Ready!"),
        ["OAuthDlgAlreadyReadyDesc"] = ("Kamu bisa langsung klik \"Login & Hubungkan Google Drive\" di bawah untuk menautkan akun Google. Jika ingin menambah akun Gmail lain, pastikan emailnya sudah ditambahkan di Test Users terlebih dahulu.", "You can click \"Sign In & Connect Google Drive\" below right away to link your Google account. If adding another Gmail account, make sure its email is added under Test Users first."),
        ["OAuthDlgOpenTestUsersQuickBtn"] = ("Tambah Email di Test Users", "Add Email in Test Users"),
        ["OAuthDlgGuideExpanderHeader"] = ("Panduan Langkah demi Langkah Membuat credentials.json (Langkah 1–4)", "Step-by-Step Guide to Create credentials.json (Steps 1–4)"),
        ["OAuthDlgReqHeader"] = ("Ikuti 4 langkah mudah di Google Cloud Console, lalu impor file JSON pada Langkah 5:", "Follow 4 easy steps in Google Cloud Console, then import your JSON file in Step 5:"),
        ["OAuthDlgStep1Title"] = ("Buat Project Google Cloud (Gratis)", "Create a Google Cloud Project (Free)"),
        ["OAuthDlgStep1Desc"] = ("Klik tombol di samping, login akun Google kamu, ketik nama project (misal: SkyVault), lalu klik Create. Tunggu beberapa detik sampai project selesai dibuat.", "Click the button on the right, sign in to Google, enter a project name (e.g., SkyVault), then click Create and wait a few seconds."),
        ["OAuthDlgStep1Btn"] = ("Buka Buat Project", "Open Create Project"),
        ["OAuthDlgStep2Title"] = ("Aktifkan Google Drive API", "Enable Google Drive API"),
        ["OAuthDlgStep2Desc"] = ("Pastikan project SkyVault sudah terpilih di bagian atas halaman Google Cloud, lalu klik tombol biru Enable (Aktifkan) agar SkyVault dapat mengakses Google Drive kamu.", "Make sure your SkyVault project is selected in the top bar of Google Cloud, then click the blue Enable button so SkyVault can access your Google Drive."),
        ["OAuthDlgStep2Btn"] = ("Buka Drive API", "Open Drive API"),
        ["OAuthDlgStep3Title"] = ("Atur Google Auth Platform & Tambahkan Email Kamu", "Set Up Google Auth Platform & Add Your Email"),
        ["OAuthDlgStep3Desc"] = ("1) Klik \"Buka Auth Overview\" — jika baru pertama kali, klik Get Started, isi App name (SkyVault), pilih email kamu, pilih External, lalu Create.\n2) Klik \"Buka Test Users\" — di bagian Test users, klik + Add users, masukkan alamat Gmail yang ingin dihubungkan (bisa tambah beberapa email untuk Multi-Vault), lalu klik Save.", "1) Click \"Open Auth Overview\" — if first time, click Get Started, set App name (SkyVault), select your email, choose External, then Create.\n2) Click \"Open Test Users\" — under Test users, click + Add users, enter the Gmail address(es) you want to connect (you can add multiple emails for Multi-Vault), then click Save."),
        ["OAuthDlgStep3OverviewBtn"] = ("Buka Auth Overview", "Open Auth Overview"),
        ["OAuthDlgStep3AudienceBtn"] = ("Buka Test Users", "Open Test Users"),
        ["OAuthDlgStep4Title"] = ("Buat OAuth Client (Desktop app) & Unduh File JSON", "Create OAuth Client (Desktop app) & Download JSON"),
        ["OAuthDlgStep4Desc"] = ("Klik + Create client → pada Application type WAJIB pilih Desktop app → beri nama SkyVault Desktop → klik Create → lalu klik Download JSON. Nama file yang terunduh biasanya client_secret_...json (sama fungsinya dengan credentials.json).", "Click + Create client → for Application type, MUST choose Desktop app → name it SkyVault Desktop → click Create → click Download JSON. The downloaded file is usually named client_secret_...json (same as credentials.json)."),
        ["OAuthDlgStep4Btn"] = ("Buka OAuth Clients", "Open OAuth Clients"),
        ["OAuthDlgStep5Title"] = ("Impor File JSON & Login Akun Google", "Import JSON File & Sign In to Google"),
        ["OAuthDlgStep1"] = ("1. Aktifkan Google Drive API pada project Google Cloud kamu.", "1. Enable the Google Drive API in your Google Cloud project."),
        ["OAuthDlgStep2"] = ("2. Tambahkan alamat email Google kamu di Google Auth Platform -> Audience -> Test Users.", "2. Add your Google email address under Google Auth Platform -> Audience -> Test Users."),
        ["OAuthDlgStep3"] = ("3. Buat OAuth Client ID bertipe Desktop app, lalu pilih file credentials.json / client_secret_...json di bawah.", "3. Create an OAuth Client ID of type Desktop app, then select your credentials.json / client_secret_...json file below."),
        ["OAuthDlgDropPrompt"] = ("Tarik & lepas file credentials.json (atau client_secret_...json) ke sini", "Drag & drop your credentials.json (or client_secret_...json) file here"),
        ["OAuthDlgBrowseBtn"] = ("Pilih File JSON...", "Browse JSON File..."),
        ["OAuthDlgReplaceJsonBtn"] = ("Ganti File JSON...", "Replace JSON File..."),
        ["OAuthDlgBrowserNoteTitle"] = ("Tips saat layar login Google muncul di browser:", "Tip when Google's sign-in screen opens in your browser:"),
        ["OAuthDlgBrowserNoteBody"] = ("Jika muncul peringatan \"Google hasn't verified this app\", klik Advanced (Lanjutan) → Go to SkyVault (unsafe) → Continue. Ini 100% normal & aman karena project Google Cloud tersebut milik kamu sendiri.", "If you see \"Google hasn't verified this app\", click Advanced → Go to SkyVault (unsafe) → Continue. This is 100% normal & safe because it is your own private Google Cloud project."),
        ["OAuthDlgDpapiNotice"] = ("File JSON & token login dienkripsi lokal dengan Windows DPAPI khusus akun Windows kamu — tidak dikirim ke server lain.", "Your JSON file & login tokens are encrypted locally with Windows DPAPI tied to your Windows account — never sent elsewhere."),
        ["OAuthDlgConnectingStatus"] = ("Membuka browser... Pilih akun Google kamu dan klik Continue / Izinkan untuk menyelesaikan login.", "Opening browser... Choose your Google account and click Continue / Allow to finish signing in."),
        ["OAuthDlgCancelLoginBtn"] = ("Batalkan Login", "Cancel Sign-In"),
        ["OAuthDlgLoginCancelled"] = ("Proses login dibatalkan. Kamu bisa klik Login lagi kapan saja.", "Sign-in was cancelled. You can click Sign In again anytime."),
        ["OAuthDlgEnableApiLink"] = ("Buka Google Drive API untuk Mengaktifkan", "Open Google Drive API to Enable"),
        ["OAuthDlgFixTestUserLink"] = ("Buka Halaman Test Users untuk Menambahkan Email", "Open Test Users Page to Add Your Email"),
        ["OAuthDlgFixClientTypeLink"] = ("Buka Halaman OAuth Clients (Pilih Desktop app)", "Open OAuth Clients Page (Choose Desktop app)"),
        ["OAuthDlgErrApiDisabledHint"] = ("Google Drive API belum aktif pada project kamu. Klik tombol di bawah, tekan Enable, tunggu ~30 detik, lalu coba login lagi.", "Google Drive API is not enabled on your project yet. Click the button below, press Enable, wait ~30 seconds, then try signing in again."),
        ["OAuthDlgErrTestUserHint"] = ("Akses ditolak karena email Google kamu belum dimasukkan ke Test Users (Langkah 3). Klik tombol di bawah → + Add users → Save, lalu coba login lagi.", "Access denied because your Google email is not listed in Test Users (Step 3). Click the button below → + Add users → Save, then try again."),
        ["OAuthDlgErrRedirectHint"] = ("File JSON kamu bukan bertipe Desktop app (redirect_uri_mismatch). Buka Langkah 4, buat Client ID bertipe Desktop app, unduh JSON barunya, lalu impor kembali.", "Your JSON client type is not Desktop app (redirect_uri_mismatch). Open Step 4, create a Desktop app Client ID, download its JSON, and re-import it."),
        ["OAuthDlgInvalidJsonFormat"] = ("File yang dipilih bukan format JSON yang valid. Pastikan kamu memilih file .json yang diunduh dari halaman OAuth Clients (Langkah 4).", "The selected file is not valid JSON. Make sure you select the .json file downloaded from the OAuth Clients page (Step 4)."),
        ["OAuthDlgServiceAccountNotSupported"] = ("File ini adalah kunci Service Account, bukan OAuth Client Desktop app. Buka Langkah 4 (OAuth Clients), buat OAuth Client ID bertipe Desktop app, lalu unduh file JSON-nya.", "This file is a Service Account key, not a Desktop app OAuth Client. Open Step 4 (OAuth Clients), create an OAuth Client ID of type Desktop app, and download its JSON."),
        ["OAuthDlgWebClientNotSupported"] = ("File JSON ini bertipe Web application, bukan Desktop app. Buka Langkah 4 (OAuth Clients), pilih Application type: Desktop app, lalu unduh dan impor file JSON yang baru.", "This JSON file is for a Web application, not a Desktop app. Open Step 4 (OAuth Clients), choose Application type: Desktop app, then download and import the new JSON file."),
        ["OAuthDlgAlreadyConfigured"] = ("Kredensial credentials.json sudah tersimpan aman. Kamu bisa langsung klik Login di bawah atau mengganti file JSON.", "Your credentials.json is already securely saved. You can click Sign In below directly or replace the JSON file."),
        ["OAuthDlgPickJsonTitle"] = ("Pilih File credentials.json / client_secret_*.json Google Cloud", "Select Google Cloud credentials.json / client_secret_*.json File"),
        ["OAuthDlgImportedFormat"] = ("Siap dipakai (terenkripsi DPAPI): {0}", "Ready to use (DPAPI encrypted): {0}"),
        ["OAuthDlgImportFirstError"] = ("Impor file credentials.json (atau client_secret_...json) pada Langkah 5 terlebih dahulu sebelum login.", "Import your credentials.json (or client_secret_...json) file in Step 5 first before signing in."),
        ["OAuthDlgActiveToastFormat"] = ("Akun {0} aktif via credentials.json: {1} klip terindeks dari Google Drive.", "Account {0} active via credentials.json: {1} clip(s) indexed from Google Drive."),
        ["OAuthDlgSyncErrorToastFormat"] = ("Indeks awal {0} mengalami kendala: {1}", "Initial index for {0} encountered an issue: {1}"),
        ["OAuthDlgSwitchedToastFormat"] = ("Akun {0} terhubung via jalur stabil credentials.json! Menyinkronkan indeks Drive...", "Account {0} connected via stable credentials.json lane! Syncing Drive index..."),
        ["OAuthDlgLoginFailedFormat"] = ("Gagal login OAuth: {0}", "OAuth sign-in failed: {0}"),

        // Core Services User-Facing Messages (AppUpdateService, FootageCopyService, DriveResumableUploadEngine)
        ["UpdateNoPublicReleaseFormat"] = ("Belum ada rilis publik yang diterbitkan di GitHub Releases (versi terpasang: v{0}).", "No public release has been published on GitHub Releases yet (installed version: v{0})."),
        ["UpdateCheckHttpErrorFormat"] = ("Gagal memeriksa pembaruan dari GitHub (HTTP {0}).", "Failed to check for updates from GitHub (HTTP {0})."),
        ["UpdateCheckNetworkErrorFormat"] = ("Tidak dapat terhubung ke server rilis GitHub: {0}", "Unable to connect to GitHub release server: {0}"),
        ["UpdateAlreadyLatestFormat"] = ("SkyVault sudah menggunakan versi terbaru (v{0}).", "SkyVault is already up to date (v{0})."),
        ["UpdateNewerAvailableFormat"] = ("Pembaruan v{0} tersedia (terpasang: v{1}).", "Update v{0} is available (installed: v{1})."),
        ["UpdateInstallerMissing"] = ("Berkas installer (.exe) belum tersedia pada rilis ini.", "Installer file (.exe) is not available for this release."),
        ["UpdateConnectingDownload"] = ("Menghubungi server unduhan GitHub Releases...", "Contacting GitHub Releases download server..."),
        ["UpdateDownloadingProgressFormat"] = ("Mengunduh pembaruan v{0} ({1} / {2})...", "Downloading update v{0} ({1} / {2})..."),
        ["UpdateInvalidPeError"] = ("Berkas unduhan tidak valid (bukan executable Windows yang sah).", "Downloaded file is invalid (not a valid Windows executable)."),
        ["UpdateVerifyingSha256"] = ("Memverifikasi tanda tangan integritas SHA-256...", "Verifying SHA-256 cryptographic signature..."),
        ["UpdateChecksumManifestMissing"] = ("Manifes checksum SHA256SUMS.txt tidak tersedia pada rilis ini. Pembaruan otomatis dibatalkan demi keamanan.", "SHA256SUMS.txt checksum manifest is missing from this release. Automatic update aborted for security."),
        ["UpdateChecksumDownloadFailedFormat"] = ("Gagal mengunduh manifes verifikasi SHA256SUMS.txt (HTTP {0}). Pembaruan dibatalkan demi keamanan.", "Failed to download SHA256SUMS.txt verification manifest (HTTP {0}). Update aborted for security."),
        ["UpdateChecksumEntryMissingFormat"] = ("Entri SHA-256 untuk '{0}' tidak ditemukan pada SHA256SUMS.txt. Pembaruan dibatalkan demi keamanan.", "No SHA-256 entry found for '{0}' in SHA256SUMS.txt. Update aborted for security."),
        ["UpdateInsecureUrlError"] = ("Tautan unduhan pembaruan harus menggunakan HTTPS yang aman.", "Update download URLs must use secure HTTPS."),
        ["UpdateSha256MismatchFormat"] = ("Verifikasi integritas SHA-256 gagal! Unduhan kemungkinan rusak (diharapkan {0}..., diterima {1}...).", "SHA-256 integrity check failed! Download may be corrupted (expected {0}..., got {1}...)."),
        ["UpdateIntegrityVerified"] = ("Integritas terverifikasi. Menyiapkan pemasangan otomatis...", "Integrity verified. Preparing automatic installation..."),

        ["CopySvcAlreadyAtDest"] = ("File sumber sudah berada di direktori tujuan", "Source file is already in the destination folder"),
        ["CopySvcIdenticalAtDest"] = ("Salinan identik (MD5 cocok) sudah ada di tujuan", "Identical copy (MD5 match) already exists in destination"),
        ["CopySvcCopyingLocal"] = ("Menyalin file lokal ke direktori tujuan...", "Copying local file to destination folder..."),
        ["CopySvcCopyingFile"] = ("Menyalin file ke direktori tujuan...", "Copying file to destination folder..."),
        ["CopySvcAccountMissingFormat"] = ("Akun Google Drive untuk '{0}' tidak ditemukan atau belum terhubung.", "Google Drive account for '{0}' was not found or is not connected."),
        ["CopySvcDownloadingFromDriveFormat"] = ("Mengunduh dari Google Drive ({0})...", "Downloading from Google Drive ({0})..."),
        ["CopySvcSavingDownload"] = ("Menyimpan hasil unduhan ke direktori tujuan...", "Saving downloaded file to destination folder..."),
        ["CopySvcNoSourceFound"] = ("Sumber file lokal maupun Google Drive tidak ditemukan.", "Neither local source nor Google Drive source was found."),

        ["EngineSourceFileMissing"] = ("File sumber footage tidak ditemukan untuk di-upload.", "Source footage file was not found for upload."),
        ["EnginePreparingDestFolder"] = ("Menyiapkan folder tujuan di Google Drive...", "Preparing destination folder on Google Drive..."),
        ["EngineOpeningResumable"] = ("Membuka sesi Resumable Upload Google Drive...", "Opening Google Drive resumable upload session..."),
        ["EngineFinalCommitTail"] = ("Menyelesaikan komit akhir di server Google Drive...", "Finalizing upload commit on Google Drive server..."),
        ["EngineResumingFromOffsetFormat"] = ("Melanjutkan upload dari {0}...", "Resuming upload from {0}..."),
        ["EngineStreamingData"] = ("Mengirim stream data ke Google Drive...", "Streaming data to Google Drive..."),
        ["EngineVerifyingServerMd5"] = ("Memverifikasi sidik jari MD5 di server Google Drive...", "Verifying MD5 checksum on Google Drive server..."),
        ["EngineMd5MismatchFormat"] = ("Integritas MD5 server tidak cocok! Lokal={0}, Cloud={1}", "Server MD5 checksum mismatch! Local={0}, Cloud={1}"),
        ["EngineUploadingSrt"] = ("Mengunggah file telemetri pendamping (.SRT)...", "Uploading companion telemetry (.SRT)..."),
        ["EngineCheckingProfileQuota"] = ("Memeriksa profil & kuota Google Drive...", "Checking Google Drive profile & storage quota..."),
        ["EngineIndexingPathFormat"] = ("Mengindeks {0}: /{1}...", "Indexing {0}: /{1}..."),
        ["EngineRefreshingToken"] = ("Memperbarui token akses Google Drive...", "Refreshing Google Drive access token..."),
        ["EngineCommitBusyRetryFormat"] = ("Antrean server publik padat, komit akhir otomatis ({0}/{1})...", "Public server queue busy, retrying final commit ({0}/{1})..."),
        ["EngineApiBusyRetryFormat"] = ("Jalur API padat, mencoba ulang ({0}/{1})...", "API busy, retrying ({0}/{1})..."),
        ["EngineNetReconnectRetryFormat"] = ("Koneksi sempat terputus, melanjutkan otomatis ({0}/{1})...", "Connection interrupted, auto-resuming ({0}/{1})..."),
        ["EngineWaitingQuotaSlotFormat"] = ("Menunggu celah kuota Google Drive ({0}/{1})...", "Waiting for Google Drive quota slot ({0}/{1})..."),
        ["EngineQuotaExhaustedError"] = ("Batas percobaan komit terlampaui karena antrean kuota project publik Rclone sedang sangat padat. Gunakan OAuth Kustom (credentials.json pribadi) untuk jalur tanpa antrean.", "Commit retry limit exceeded because the shared Rclone public project quota is heavily congested. Use Custom OAuth (personal credentials.json) for a dedicated queue-free lane."),

        // Flight Map Page ("Peta Penerbangan")
        ["FlightMapTitle"] = ("Peta Penerbangan", "Flight Map"),
        ["FlightMapFilterAll"] = ("Semua", "All"),
        ["FlightMapFilterCloud"] = ("Cloud", "Cloud"),
        ["FlightMapFilterMemoryCard"] = ("Kartu Memori", "Memory Card"),
        ["FlightMapLayerSatellite"] = ("Satelit", "Satellite"),
        ["FlightMapLayerStreet"] = ("Peta Jalan", "Street"),
        ["FlightMapTooltipSwitchLayer"] = ("Ganti Tampilan Peta (Satelit / Peta Jalan)", "Switch Map Layer (Satellite / Street)"),
        ["FlightMapTooltipFitAll"] = ("Pusatkan & tampilkan semua penerbangan", "Center & fit all flights"),
        ["FlightMapTooltipToggleList"] = ("Tampilkan / sembunyikan daftar penerbangan", "Show / hide flight list"),
        ["FlightMapTooltipZoomIn"] = ("Perbesar Zoom (+)", "Zoom In (+)"),
        ["FlightMapTooltipZoomOut"] = ("Perkecil Zoom (-)", "Zoom Out (-)"),
        ["FlightMapListHeader"] = ("Daftar Penerbangan", "Flight List"),
        ["FlightMapStatsFormat"] = ("{0} titik  •  {1} footage", "{0} points  •  {1} clips"),
        ["FlightMapSingleClipStatsFormat"] = ("{0} footage terpetakan", "{0} mapped clips"),
        ["FlightMapLoadingTrajectory"] = ("Memuat lintasan penerbangan...", "Loading flight path..."),
        ["FlightMapIndexingGps"] = ("Memuat koordinat penerbangan dari Cloud & Kartu Memori...", "Loading flight GPS coordinates from Cloud & Memory Card..."),
        ["FlightMapNoTrajectoryNote"] = ("Titik lokasi GPS (tanpa data lintasan .SRT)", "GPS location point (no .SRT path data)"),
        ["FlightMapHoverPointLabel"] = ("Posisi Hover", "Hover Point"),
        ["FlightMapPathLengthFormat"] = ("Lintasan {0}", "Path {0}"),
        ["FlightMapMaxAltFormat"] = ("Maks {0:0} m", "Max {0:0} m"),
        ["FlightMapBtnPlayFootage"] = ("Putar Footage", "Play Footage"),
        ["FlightMapBtnFocusPath"] = ("Fokus Lintasan", "Focus Path"),
        ["FlightMapBtnZoomCluster"] = ("Perbesar Area", "Zoom Into Area"),
        ["FlightMapClusterCountFormat"] = ("{0} footage terkait", "{0} related clips"),
        ["FlightMapHoverHint"] = ("Arahkan mouse ke titik untuk melihat animasi lintasan & footage terkait", "Hover over any point to preview animated flight path & related footage"),
        ["FlightMapPinnedHint"] = ("Titik disematkan • Klik latar peta untuk melepas", "Point pinned • Click map background to unpin"),
        ["FlightMapLegendSynced"] = ("SD + Cloud", "SD + Cloud"),
        ["FlightMapLegendCloud"] = ("Cloud", "Cloud"),
        ["FlightMapLegendLocal"] = ("Kartu Memori", "Memory Card"),
        ["FlightMapEmptyTitle"] = ("Belum Ada Data Peta Penerbangan", "No Flight Map Data Yet"),
        ["FlightMapEmptyDesc"] = ("Peta penerbangan menampilkan titik lepas landas & lintasan dari footage linimasa yang memiliki telemetri GPS (.SRT) di Cloud maupun di Kartu Memori.", "The flight map displays takeoff points and flight paths from timeline footage with GPS telemetry (.SRT) stored in the Cloud or on a Memory Card."),
        ["FlightMapEmptyFilteredTitle"] = ("Tidak Ada Penerbangan yang Cocok", "No Matching Flights"),
        ["FlightMapEmptyFilteredDesc"] = ("Ubah filter sumber atau kata kunci pencarian untuk melihat penerbangan lainnya di peta.", "Adjust the source filter or search query to view other flights on the map."),
        ["FlightMapBtnShowAllSources"] = ("Tampilkan Semua Sumber", "Show All Sources"),
        ["FlightMapUnknownLocation"] = ("Lokasi Penerbangan", "Flight Location"),
        ["FlightMapReplayPathTip"] = ("Putar ulang animasi lintasan", "Replay flight path animation"),
        ["FlightMapOpenMediaTip"] = ("Klik untuk memutar footage", "Click to play footage"),
        ["FlightMapHoverRowHint"] = ("Arahkan ke klip untuk menyorot lintasan, klik untuk memutar", "Hover a clip to spotlight its path, click to play"),
        ["FlightMapTooltipMoveCard"] = ("Pindahkan posisi jendela footage agar tidak menutupi lintasan (atau geser kartu)", "Switch footage card position to clear flight path (or drag card)")
    };

    public static IReadOnlyCollection<string> RegisteredKeys => Translations.Keys;

    public static bool HasKey(string key) => Translations.ContainsKey(key);

    public bool IsIndonesian => _languageCode.StartsWith("id", StringComparison.OrdinalIgnoreCase);

    public CultureInfo CurrentCulture => IsIndonesian ? IdCulture : EnCulture;

    public string LanguageCode
    {
        get => _languageCode;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) || value.StartsWith("id", StringComparison.OrdinalIgnoreCase)
                ? "id-ID"
                : "en-US";
            if (SetProperty(ref _languageCode, normalized))
            {
                OnPropertyChanged(string.Empty);
            }
        }
    }

    public string this[string key]
    {
        get
        {
            if (Translations.TryGetValue(key, out var pair))
            {
                return IsIndonesian ? pair.Id : pair.En;
            }
            return key;
        }
    }

    public string Format(string key, params object?[] args) =>
        string.Format(CurrentCulture, this[key], args);

    public string FormatFileCountAndBytes(int count, long bytes, string formattedBytes) =>
        count == 1
            ? Format("FileCountSizeSingleFormat", count, formattedBytes)
            : Format("FileCountSizeFormat", count, formattedBytes);

    // Strongly-typed properties for WinUI 3 x:Bind compatibility
    public string NavTimeline => this["NavTimeline"];
    public string NavFavorites => this["NavFavorites"];
    public string NavFlightMap => this["NavFlightMap"];
    public string NavSources => this["NavSources"];
    public string NavTransfers => this["NavTransfers"];
    public string NavDriveExplorer => this["NavDriveExplorer"];
    public string NavAccounts => this["NavAccounts"];
    public string NavSettings => this["NavSettings"];
    public string SearchPlaceholder => this["SearchPlaceholder"];
    public string ActiveUploadTarget => this["ActiveUploadTarget"];
    public string BtnOpenFolder => this["BtnOpenFolder"];
    public string TooltipOpenDestFolder => this["TooltipOpenDestFolder"];
    public string TooltipCancelCopy => this["TooltipCancelCopy"];
    public string TooltipClosePanel => this["TooltipClosePanel"];
    public string TooltipPauseResumeUpload => this["TooltipPauseResumeUpload"];
    public string TooltipMinimize => this["TooltipMinimize"];
    public string TooltipOpenCopyErrorLog => this["TooltipOpenCopyErrorLog"];
    public string BtnErrorLogShort => this["BtnErrorLogShort"];
    public string BtnRetry => this["BtnRetry"];
    public string LinkQueueDetails => this["LinkQueueDetails"];
    public string TooltipExpandUploadCard => this["TooltipExpandUploadCard"];
    public string TooltipDismissNotification => this["TooltipDismissNotification"];
    public string Cancel => this["Cancel"];
    public string Close => this["Close"];
    public string Refresh => this["Refresh"];

    public string FilterAll => this["FilterAll"];
    public string FilterPending => this["FilterPending"];
    public string FilterSynced => this["FilterSynced"];
    public string FilterOnSd => this["FilterOnSd"];
    public string MediaAll => this["MediaAll"];
    public string MediaVideo => this["MediaVideo"];
    public string MediaPhoto => this["MediaPhoto"];
    public string AccountAll => this["AccountAll"];
    public string LabelPendingColon => this["LabelPendingColon"];
    public string LabelSyncedColon => this["LabelSyncedColon"];
    public string SessionLabelPlaceholder => this["SessionLabelPlaceholder"];
    public string BtnSyncNew => this["BtnSyncNew"];
    public string BtnQuickOffload => this["BtnQuickOffload"];
    public string BtnUploadToDrive => this["BtnUploadToDrive"];
    public string BtnQuickOffloadShort => this["BtnQuickOffloadShort"];
    public string BtnCopyTo => this["BtnCopyTo"];
    public string CopyToDialogTitle => this["CopyToDialogTitle"];
    public string BtnFreeUpSpace => this["BtnFreeUpSpace"];
    public string BtnFreeUpSafeSpace => this["BtnFreeUpSafeSpace"];
    public string TooltipRescan => this["TooltipRescan"];
    public string TimelineScrubberTooltip => this["TimelineScrubberTooltip"];
    public string EmptyTimelineTitle => this["EmptyTimelineTitle"];
    public string EmptyTimelineDesc => this["EmptyTimelineDesc"];

    public string ViewerBackShort => this["ViewerBackShort"];
    public string ViewerSourceOriginal => this["ViewerSourceOriginal"];
    public string ViewerQualityTooltip => this["ViewerQualityTooltip"];
    public string ViewerHudToggle => this["ViewerHudToggle"];
    public string ViewerOpenDriveShort => this["ViewerOpenDriveShort"];
    public string ViewerInfoTooltip => this["ViewerInfoTooltip"];
    public string ViewerConnectingStream => this["ViewerConnectingStream"];
    public string ViewerPrevTooltip => this["ViewerPrevTooltip"];
    public string ViewerNextTooltip => this["ViewerNextTooltip"];
    public string ViewerDetailsHeader => this["ViewerDetailsHeader"];
    public string ViewerMediaInfoHeader => this["ViewerMediaInfoHeader"];
    public string ViewerStorageLocationHeader => this["ViewerStorageLocationHeader"];
    public string ViewerMd5Header => this["ViewerMd5Header"];
    public string ViewerStatusSynced => this["ViewerStatusSynced"];
    public string ViewerFavoriteAdd => this["ViewerFavoriteAdd"];
    public string ViewerFavoriteActive => this["ViewerFavoriteActive"];
    public string ViewerFavoriteRemoveTip => this["ViewerFavoriteRemoveTip"];
    public string ViewerTagsSectionHeader => this["ViewerTagsSectionHeader"];
    public string ViewerTagsLabel => this["ViewerTagsLabel"];
    public string ViewerTagPlaceholder => this["ViewerTagPlaceholder"];
    public string ViewerTagAddTooltip => this["ViewerTagAddTooltip"];
    public string ViewerTagButtonTooltip => this["ViewerTagButtonTooltip"];
    public string ViewerTagEmptyHint => this["ViewerTagEmptyHint"];
    public string ViewerTagRemoveTooltip => this["ViewerTagRemoveTooltip"];
    public string ViewerTagFlyoutTitle => this["ViewerTagFlyoutTitle"];

    public string FavoritesPageTitle => this["FavoritesPageTitle"];
    public string FavoritesFilterAllLabeled => this["FavoritesFilterAllLabeled"];
    public string FavoritesFilterOnlyFavorites => this["FavoritesFilterOnlyFavorites"];
    public string FavoritesFilterOnlyTagged => this["FavoritesFilterOnlyTagged"];
    public string FavoritesAllTagsPill => this["FavoritesAllTagsPill"];
    public string FavoritesEmptyTitle => this["FavoritesEmptyTitle"];
    public string FavoritesEmptyDesc => this["FavoritesEmptyDesc"];
    public string FavoritesEmptyFilteredTitle => this["FavoritesEmptyFilteredTitle"];
    public string FavoritesEmptyFilteredDesc => this["FavoritesEmptyFilteredDesc"];
    public string FavoritesBtnOpenTimeline => this["FavoritesBtnOpenTimeline"];
    public string FavoritesBtnResetFilter => this["FavoritesBtnResetFilter"];

    public string SourcesHeader => this["SourcesHeader"];
    public string SourcesRescan => this["SourcesRescan"];
    public string SourcesRemovableSection => this["SourcesRemovableSection"];
    public string SourcesNoSdCard => this["SourcesNoSdCard"];
    public string SourcesStagingSection => this["SourcesStagingSection"];
    public string SourcesActiveBufferColon => this["SourcesActiveBufferColon"];
    public string SourcesWatchedSection => this["SourcesWatchedSection"];
    public string SourcesAddFolder => this["SourcesAddFolder"];
    public string SourcesChangeStaging => this["SourcesChangeStaging"];
    public string SourcesAutoCleanStaging => this["SourcesAutoCleanStaging"];
    public string SourcesRemoveWatchedTip => this["SourcesRemoveWatchedTip"];

    public string TransfersHeader => this["TransfersHeader"];
    public string TransfersActiveSpeedLabel => this["TransfersActiveSpeedLabel"];
    public string TransfersQueueProgressLabel => this["TransfersQueueProgressLabel"];
    public string TransfersEtaLabel => this["TransfersEtaLabel"];
    public string TransfersClearDone => this["TransfersClearDone"];
    public string TransfersRetryAllFailed => this["TransfersRetryAllFailed"];
    public string TransfersDiagBtn => this["TransfersDiagBtn"];
    public string TransfersDiagTip => this["TransfersDiagTip"];
    public string TransfersSpeedLimit => this["TransfersSpeedLimit"];
    public string SpeedUnlimited => this["SpeedUnlimited"];
    public string TransfersTabActive => this["TransfersTabActive"];
    public string TransfersTabCompleted => this["TransfersTabCompleted"];
    public string TransfersTabFailed => this["TransfersTabFailed"];
    public string BtnCopyError => this["BtnCopyError"];
    public string TooltipCopyJobError => this["TooltipCopyJobError"];
    public string TooltipRetryJob => this["TooltipRetryJob"];
    public string TooltipCancelJob => this["TooltipCancelJob"];
    public string LinkViewFullLog => this["LinkViewFullLog"];

    public string ExplorerSelectAccountPlaceholder => this["ExplorerSelectAccountPlaceholder"];
    public string ExplorerMyDrive => this["ExplorerMyDrive"];
    public string ExplorerDroneRootBtn => this["ExplorerDroneRootBtn"];
    public string ExplorerFilterPlaceholder => this["ExplorerFilterPlaceholder"];
    public string ExplorerTipUpFolder => this["ExplorerTipUpFolder"];
    public string ExplorerTipRefresh => this["ExplorerTipRefresh"];
    public string ExplorerBtnNewFolder => this["ExplorerBtnNewFolder"];
    public string ExplorerBtnUploadFile => this["ExplorerBtnUploadFile"];
    public string ExplorerBtnDownloadPc => this["ExplorerBtnDownloadPc"];
    public string ExplorerBtnRename => this["ExplorerBtnRename"];
    public string ExplorerBtnDelete => this["ExplorerBtnDelete"];
    public string ExplorerTipOpenWeb => this["ExplorerTipOpenWeb"];
    public string ExplorerColName => this["ExplorerColName"];
    public string ExplorerColSize => this["ExplorerColSize"];
    public string ExplorerColModified => this["ExplorerColModified"];
    public string ExplorerColMd5 => this["ExplorerColMd5"];
    public string ExplorerNoAccountTitle => this["ExplorerNoAccountTitle"];
    public string ExplorerNoAccountBtn => this["ExplorerNoAccountBtn"];
    public string ExplorerEmptyFolder => this["ExplorerEmptyFolder"];

    public string AccountsHeader => this["AccountsHeader"];
    public string AccountsSubtitle => this["AccountsSubtitle"];
    public string AccountsQuotaLabel => this["AccountsQuotaLabel"];
    public string BtnOAuthWizard => this["BtnOAuthWizard"];
    public string BtnCustomOAuthJson => this["BtnCustomOAuthJson"];
    public string BtnAddGoogleAccount => this["BtnAddGoogleAccount"];
    public string BtnConnectOneClick => this["BtnConnectOneClick"];
    public string TooltipRcloneAlternative => this["TooltipRcloneAlternative"];
    public string AccountsRecommendedBadge => this["AccountsRecommendedBadge"];
    public string AccountsBrowserLoginHint => this["AccountsBrowserLoginHint"];
    public string AccountsEmptyTitle => this["AccountsEmptyTitle"];
    public string AccountsEmptyRecommendation => this["AccountsEmptyRecommendation"];
    public string AccountsQuickFlowStep1 => this["AccountsQuickFlowStep1"];
    public string AccountsQuickFlowStep2 => this["AccountsQuickFlowStep2"];
    public string AccountsQuickFlowStep3 => this["AccountsQuickFlowStep3"];
    public string AccountsQuickFlowStep4 => this["AccountsQuickFlowStep4"];
    public string BtnConnectOneClickNoJson => this["BtnConnectOneClickNoJson"];
    public string BtnUseCustomOAuthFile => this["BtnUseCustomOAuthFile"];
    public string AccountsRcloneWarningNote => this["AccountsRcloneWarningNote"];
    public string BtnUpgradeToJson => this["BtnUpgradeToJson"];
    public string AccountsRcloneUpgradeNotice => this["AccountsRcloneUpgradeNotice"];
    public string BtnSetActiveTarget => this["BtnSetActiveTarget"];
    public string BtnSyncCloudIndex => this["BtnSyncCloudIndex"];
    public string BtnRenameFolder => this["BtnRenameFolder"];
    public string TooltipDisconnectAccount => this["TooltipDisconnectAccount"];
    public string AccountsDroneRootPrefix => this["AccountsDroneRootPrefix"];
    public string AccountsIndexedClipsSuffix => this["AccountsIndexedClipsSuffix"];

    public string SettingsHeader => this["SettingsHeader"];
    public string SettingsLanguage => this["SettingsLanguage"];
    public string SettingsTheme => this["SettingsTheme"];
    public string ThemeDark => this["ThemeDark"];
    public string ThemeLight => this["ThemeLight"];
    public string ThemeSystem => this["ThemeSystem"];
    public string SettingsDisplayScalingSection => this["SettingsDisplayScalingSection"];
    public string SettingsUiScaleTitle => this["SettingsUiScaleTitle"];
    public string SettingsUiScaleDesc => this["SettingsUiScaleDesc"];
    public string SettingsTextScaleTitle => this["SettingsTextScaleTitle"];
    public string SettingsTextScaleDesc => this["SettingsTextScaleDesc"];
    public string SettingsScaleResetBtn => this["SettingsScaleResetBtn"];
    public string SettingsScaleDefaultLabel => this["SettingsScaleDefaultLabel"];
    public string SettingsTextScalePreviewTitle => this["SettingsTextScalePreviewTitle"];
    public string SettingsTextScalePreviewSample => this["SettingsTextScalePreviewSample"];
    public string TooltipDecreaseUiScale => this["TooltipDecreaseUiScale"];
    public string TooltipIncreaseUiScale => this["TooltipIncreaseUiScale"];
    public string TooltipDecreaseTextScale => this["TooltipDecreaseTextScale"];
    public string TooltipIncreaseTextScale => this["TooltipIncreaseTextScale"];
    public string TooltipResetScaling => this["TooltipResetScaling"];
    public string SettingsCloudQualityTitle => this["SettingsCloudQualityTitle"];
    public string SettingsCloudQualityDesc => this["SettingsCloudQualityDesc"];
    public string QualityAuto => this["QualityAuto"];
    public string QualityDataSaver => this["QualityDataSaver"];
    public string QualityStandard => this["QualityStandard"];
    public string QualityOriginal => this["QualityOriginal"];
    public string SettingsCompanion => this["SettingsCompanion"];
    public string SettingsSyncProxy => this["SettingsSyncProxy"];
    public string SettingsTray => this["SettingsTray"];
    public string SettingsLiveVerify => this["SettingsLiveVerify"];
    public string SettingsAutoUpdateTitle => this["SettingsAutoUpdateTitle"];
    public string SettingsCheckUpdateBtn => this["SettingsCheckUpdateBtn"];
    public string SettingsAutoCheckUpdates => this["SettingsAutoCheckUpdates"];
    public string SettingsChangelogTitle => this["SettingsChangelogTitle"];
    public string SettingsChangelogLatestTab => this["SettingsChangelogLatestTab"];
    public string SettingsChangelogFullTab => this["SettingsChangelogFullTab"];
    public string SettingsChangelogOpenFullDialogBtn => this["SettingsChangelogOpenFullDialogBtn"];
    public string PostUpdateCardViewFullBtn => this["PostUpdateCardViewFullBtn"];
    public string PostUpdateCardDismissBtn => this["PostUpdateCardDismissBtn"];
    public string SettingsDiagTitle => this["SettingsDiagTitle"];
    public string SettingsDiagDesc => this["SettingsDiagDesc"];
    public string SettingsCopyErrorLogsBtn => this["SettingsCopyErrorLogsBtn"];
    public string SettingsOpenFullLogViewerBtn => this["SettingsOpenFullLogViewerBtn"];

    public string FlightMapTitle => this["FlightMapTitle"];
    public string FlightMapFilterAll => this["FlightMapFilterAll"];
    public string FlightMapFilterCloud => this["FlightMapFilterCloud"];
    public string FlightMapFilterMemoryCard => this["FlightMapFilterMemoryCard"];
    public string FlightMapLayerSatellite => this["FlightMapLayerSatellite"];
    public string FlightMapLayerStreet => this["FlightMapLayerStreet"];
    public string FlightMapTooltipSwitchLayer => this["FlightMapTooltipSwitchLayer"];
    public string FlightMapTooltipFitAll => this["FlightMapTooltipFitAll"];
    public string FlightMapTooltipToggleList => this["FlightMapTooltipToggleList"];
    public string FlightMapTooltipZoomIn => this["FlightMapTooltipZoomIn"];
    public string FlightMapTooltipZoomOut => this["FlightMapTooltipZoomOut"];
    public string FlightMapListHeader => this["FlightMapListHeader"];
    public string FlightMapLoadingTrajectory => this["FlightMapLoadingTrajectory"];
    public string FlightMapIndexingGps => this["FlightMapIndexingGps"];
    public string FlightMapNoTrajectoryNote => this["FlightMapNoTrajectoryNote"];
    public string FlightMapBtnPlayFootage => this["FlightMapBtnPlayFootage"];
    public string FlightMapBtnFocusPath => this["FlightMapBtnFocusPath"];
    public string FlightMapBtnZoomCluster => this["FlightMapBtnZoomCluster"];
    public string FlightMapHoverHint => this["FlightMapHoverHint"];
    public string FlightMapPinnedHint => this["FlightMapPinnedHint"];
    public string FlightMapLegendSynced => this["FlightMapLegendSynced"];
    public string FlightMapLegendCloud => this["FlightMapLegendCloud"];
    public string FlightMapLegendLocal => this["FlightMapLegendLocal"];
    public string FlightMapEmptyTitle => this["FlightMapEmptyTitle"];
    public string FlightMapEmptyDesc => this["FlightMapEmptyDesc"];
    public string FlightMapEmptyFilteredTitle => this["FlightMapEmptyFilteredTitle"];
    public string FlightMapEmptyFilteredDesc => this["FlightMapEmptyFilteredDesc"];
    public string FlightMapBtnShowAllSources => this["FlightMapBtnShowAllSources"];
    public string FlightMapReplayPathTip => this["FlightMapReplayPathTip"];
    public string FlightMapOpenMediaTip => this["FlightMapOpenMediaTip"];
    public string FlightMapHoverRowHint => this["FlightMapHoverRowHint"];
    public string FlightMapTooltipMoveCard => this["FlightMapTooltipMoveCard"];
}
