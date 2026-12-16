namespace SkyVault.Core.Localization;

internal static partial class LocalizationCatalog
{
    internal static Dictionary<string, (string Id, string En)> BuildAll()
    {
        var all = new Dictionary<string, (string Id, string En)>(StringComparer.OrdinalIgnoreCase);
        AddShellAndTimeline(all);
        AddViewerAndFavorites(all);
        AddSourcesAndTransfers(all);
        AddAccountsAndExplorer(all);
        AddSettingsAndDialogs(all);
        AddServicesAndFlightMap(all);
        return all;
    }

    private static void AddShellAndTimeline(Dictionary<string, (string Id, string En)> t)
    {
        // Navigation & App Shell
        t["AppName"] = ("SkyVault", "SkyVault");
        t["NavTimeline"] = ("Linimasa", "Timeline");
        t["NavFavorites"] = ("Favorit", "Favorites");
        t["NavFlightMap"] = ("Peta Penerbangan", "Flight Map");
        t["NavSources"] = ("Sumber & Kartu SD", "Sources & SD Cards");
        t["NavTransfers"] = ("Antrean Sinkronisasi", "Sync Queue");
        t["NavDriveExplorer"] = ("Manajer File Drive", "Drive File Explorer");
        t["NavAccounts"] = ("Akun Google Drive", "Google Drive Accounts");
        t["NavSettings"] = ("Pengaturan", "Settings");

        t["SearchPlaceholder"] = ("Cari tanggal, lokasi, tag, DJI_0042, atau akun...", "Search date, location, tag, DJI_0042, or account...");
        t["ActiveUploadTarget"] = ("TARGET UPLOAD AKTIF", "ACTIVE UPLOAD TARGET");
        t["StagingBuffer"] = ("BUFFER STAGING PC", "PC STAGING BUFFER");
        t["NoDriveAccountShort"] = ("Belum ada akun Drive", "No Drive account");
        t["ConnectGoogleDrive"] = ("Hubungkan Google Drive", "Connect Google Drive");
        t["UpdateAvailablePill"] = ("Pembaruan Tersedia", "Update Available");
        t["UpdateVersionPillFormat"] = ("Pembaruan v{0}", "Update v{0}");
        t["UpdateAvailableToastFormat"] = ("Versi baru SkyVault v{0} tersedia! Klik tombol Pembaruan di kanan atas untuk memasang otomatis.", "New version SkyVault v{0} is available! Click the Update button at the top right to install automatically.");
        t["SingleInstanceAlreadyRunningToast"] = ("SkyVault sudah berjalan — mengembalikan jendela yang aktif.", "SkyVault is already running — restoring the active window.");

        t["BtnOpenFolder"] = ("Buka Folder", "Open Folder");
        t["TooltipOpenDestFolder"] = ("Buka Direktori Tujuan di File Explorer", "Open Destination Folder in File Explorer");
        t["TooltipCancelCopy"] = ("Batalkan Penyalinan", "Cancel Copy");
        t["TooltipClosePanel"] = ("Tutup Panel", "Close Panel");
        t["TooltipPauseResumeUpload"] = ("Jeda / Lanjutkan Upload", "Pause / Resume Upload");
        t["TooltipMinimize"] = ("Kecilkan (Minimize)", "Minimize");
        t["TooltipOpenCopyErrorLog"] = ("Buka & salin log error lengkap", "Open & copy full error log");
        t["BtnErrorLogShort"] = ("Log Error", "Error Log");
        t["BtnRetry"] = ("Coba Lagi", "Retry");
        t["LinkQueueDetails"] = ("Detail Antrean", "Queue Details");
        t["TooltipExpandUploadCard"] = ("Klik untuk memperbesar kartu progres upload", "Click to expand upload progress card");
        t["TooltipDismissNotification"] = ("Tutup Notifikasi", "Dismiss Notification");
        t["Cancel"] = ("Batal", "Cancel");
        t["Close"] = ("Tutup", "Close");
        t["Refresh"] = ("Segarkan", "Refresh");

        t["CloseWarnTitle"] = ("Peringatan: Transfer Sedang Berjalan", "Warning: Active Transfer in Progress");
        t["CloseWarnUploadBodyFormat"] = ("Saat ini SkyVault masih meng-upload {0} klip footage ke Google Drive ({1}).\n\nMenutup penuh aplikasi sekarang akan menghentikan proses transfer yang sedang berjalan.", "SkyVault is currently uploading {0} footage clip(s) to Google Drive ({1}).\n\nClosing the application completely will interrupt the active transfer.");
        t["CloseWarnCopyBodyFormat"] = ("Saat ini SkyVault masih menjalankan proses penyalinan / pengunduhan file ({0}).\n\nMenutup penuh aplikasi sekarang akan menghentikan proses tersebut.", "SkyVault is currently copying / downloading files ({0}).\n\nClosing the application completely will interrupt this operation.");
        t["CloseWarnUploadStatusFormat"] = ("Saat ini SkyVault masih meng-upload {0} klip footage ke Google Drive ({1}).", "SkyVault is currently uploading {0} footage clip(s) to Google Drive ({1}).");
        t["CloseWarnCopyStatusFormat"] = ("Saat ini SkyVault masih menjalankan proses penyalinan / pengunduhan file ({0}).", "SkyVault is currently copying / downloading files ({0}).");
        t["CloseWarnUploadConsequence"] = ("Menutup penuh aplikasi sekarang akan menghentikan proses transfer yang sedang berjalan.", "Closing the application completely will interrupt the active transfer.");
        t["CloseWarnCopyConsequence"] = ("Menutup penuh aplikasi sekarang akan menghentikan proses penyalinan / pengunduhan yang sedang berjalan.", "Closing the application completely will interrupt the active copy or download operation.");
        t["CloseWarnBtnTray"] = ("Sembunyikan ke System Tray (Tetap Jalan)", "Minimize to System Tray (Keep Running)");
        t["CloseWarnBtnExit"] = ("Hentikan & Keluar", "Stop & Exit");
        t["CloseWarnBtnStay"] = ("Tetap di SkyVault", "Stay in SkyVault");
        t["TrayRunningTitle"] = ("SkyVault Berjalan di System Tray", "SkyVault Running in System Tray");
        t["TrayRunningBody"] = ("Proses upload footage ke Google Drive tetap dilanjutkan dengan aman di latar belakang.", "Footage uploads to Google Drive will safely continue in the background.");

        // System Tray & Global Notifications
        t["TrayReady"] = ("SkyVault Siap", "SkyVault Ready");
        t["TrayOpenGallery"] = ("Buka Galeri SkyVault", "Open SkyVault Gallery");
        t["TrayResumeSync"] = ("Lanjutkan Sinkronisasi", "Resume Sync");
        t["TrayPauseSync"] = ("Jeda Sementara Sinkronisasi", "Pause Sync");
        t["TrayExitFull"] = ("Keluar Sepenuhnya", "Exit Completely");
        t["TraySyncPausedStatus"] = ("SkyVault - Sinkronisasi Dijeda", "SkyVault - Sync Paused");
        t["TraySyncAllDoneStatus"] = ("SkyVault - Seluruh Sinkronisasi Selesai", "SkyVault - All Syncs Completed");
        t["TraySyncDoneTitle"] = ("Sinkronisasi Google Drive Selesai", "Google Drive Sync Completed");
        t["TraySyncDoneBodyFormat"] = ("Seluruh {0} klip footage telah ter-upload dan terverifikasi MD5 100%.", "All {0} footage clip(s) have been uploaded and 100% MD5 verified.");
        t["TrayQuickOffloadDoneTitle"] = ("Quick Offload Selesai - Kartu Memori Aman Dilepas", "Quick Offload Complete - Safe to Eject Card");
        t["TrayQuickOffloadDoneBodyFormat"] = ("Seluruh {0} klip baru telah disalin ke PC dan sedang di-upload ke Google Drive.", "All {0} new clip(s) have been copied to your PC and are uploading to Google Drive.");
        t["SdDetectedTitle"] = ("Kartu Memori Drone Terdeteksi", "Drone Memory Card Detected");
        t["SdDetectedBodyFormat"] = ("{0}: {1} klip belum di-upload, {2} sudah aman di Cloud.", "{0}: {1} clip(s) not uploaded, {2} backed up in Cloud.");
        t["UiErrorToastFormat"] = ("Terjadi kendala antarmuka (tersimpan di Log Error): {0}", "A UI error occurred (saved to Error Log): {0}");

        // Timeline & Filters
        t["FilterAll"] = ("Semua", "All");
        t["FilterPending"] = ("Belum Di-upload", "Not Uploaded");
        t["FilterSynced"] = ("Sudah di Cloud", "Backed Up in Cloud");
        t["FilterOnSd"] = ("Di Kartu Memori", "On Memory Card");

        t["MediaAll"] = ("Semua Media", "All Media");
        t["MediaVideo"] = ("Video (.MP4 / .MOV)", "Videos (.MP4 / .MOV)");
        t["MediaPhoto"] = ("Foto & RAW (.JPG / .DNG)", "Photos & RAW (.JPG / .DNG)");
        t["AccountAll"] = ("Semua Akun Drive", "All Drive Accounts");

        t["LabelPendingColon"] = ("Belum Upload: ", "Not Uploaded: ");
        t["LabelSyncedColon"] = ("Sudah di Cloud: ", "Backed Up in Cloud: ");
        t["SessionLabelPlaceholder"] = ("Label sesi/lokasi (mis. Pantai Melasti)", "Session/location label (e.g. Melasti Beach)");
        t["BtnSyncNew"] = ("Sync Klip Baru", "Sync New Clips");
        t["BtnQuickOffload"] = ("Quick Offload ke PC", "Quick Offload to PC");
        t["BtnUploadToDrive"] = ("Upload ke Drive", "Upload to Drive");
        t["BtnQuickOffloadShort"] = ("Quick Offload PC", "Quick Offload PC");
        t["BtnCopyTo"] = ("Salin ke", "Copy to");
        t["CopyToDialogTitle"] = ("Pilih Direktori Tujuan Penyalinan", "Select Destination Folder");
        t["PickLocalFootageFolderTitle"] = ("Pilih Folder Footage Drone Lokal", "Select Local Drone Footage Folder");
        t["PickStagingFolderTitle"] = ("Pilih Folder Buffer Staging PC", "Select PC Staging Buffer Folder");
        t["PickFolderDefaultTitle"] = ("Pilih Folder", "Select Folder");
        t["FileFilterAllFiles"] = ("Semua File (*.*)", "All Files (*.*)");
        t["FileFilterDroneMedia"] = ("Media Drone (*.mp4;*.mov;*.jpg;*.dng;*.srt)", "Drone Media (*.mp4;*.mov;*.jpg;*.dng;*.srt)");
        t["FileFilterJson"] = ("Kredensial JSON (*.json)", "JSON Credentials (*.json)");
        t["BtnFreeUpSpace"] = ("Kosongkan Ruang", "Free Up Space");
        t["BtnFreeUpSafeSpace"] = ("Kosongkan Ruang Aman", "Free Up Safe Space");
        t["BtnSelectAllGroup"] = ("Pilih Satu Hari", "Select Day");
        t["TooltipRescan"] = ("Pindai Ulang", "Rescan");
        t["TimelineScrubberTooltip"] = ("Geser atau klik untuk navigasi cepat ke tanggal footage", "Drag or click to quickly navigate to a footage date");
        t["SelectedSummaryFormat"] = ("{0} dipilih ({1})", "{0} selected ({1})");

        t["BadgeLocalOnly"] = ("Belum Upload", "Not Uploaded");
        t["BadgeSyncedBoth"] = ("Aman (SD + Cloud)", "Safe (SD + Cloud)");
        t["BadgeCloudOnly"] = ("Tersimpan di Cloud", "Saved in Cloud");
        t["BadgeStaging"] = ("Menyalin ke PC", "Offloading to PC");
        t["BadgeUploading"] = ("Meng-upload", "Uploading");
        t["BadgePaused"] = ("Dijeda", "Paused");
        t["BadgeError"] = ("Perlu Perhatian", "Needs Attention");

        t["EmptyTimelineTitle"] = ("Belum Ada Footage Terindeks", "No Footage Indexed Yet");
        t["EmptyTimelineDesc"] = ("Colokkan kartu memori drone, tambahkan folder lokal di menu Sumber, atau hubungkan akun Google Drive untuk melihat linimasa terpadu.", "Insert a drone memory card, add a local folder in Sources, or connect a Google Drive account to view your unified timeline.");

        t["SyncIconTipCloudOnlyFormat"] = ("Tersimpan di Google Drive{0}", "Saved in Google Drive{0}");
        t["SyncIconTipSyncedSdFormat"] = ("Sudah di-upload ke Google Drive{0} & masih ada di Kartu Memori", "Uploaded to Google Drive{0} & still on Memory Card");
        t["SyncIconTipSyncedPcFormat"] = ("Sudah di-upload ke Google Drive{0} & tersimpan di PC", "Uploaded to Google Drive{0} & stored on PC");
        t["SyncIconTipLocalSd"] = ("Belum di-upload (Hanya di Kartu Memori)", "Not uploaded (Memory Card only)");
        t["SyncIconTipLocalPc"] = ("Belum di-upload (Hanya di PC)", "Not uploaded (PC only)");
        t["SyncIconTipSyncing"] = ("Sedang disinkronkan ke Google Drive", "Syncing to Google Drive");
        t["SyncIconTipPaused"] = ("Sinkronisasi dijeda", "Sync paused");
        t["SyncIconTipError"] = ("Gagal sinkronisasi — buka antrean untuk detail", "Sync failed — open queue for details");
    }
}
