namespace SkyVault.Core.Localization;

internal static partial class LocalizationCatalog
{
    private static void AddSourcesAndTransfers(Dictionary<string, (string Id, string En)> t)
    {
        // Sources Page & Models
        t["SourcesHeader"] = ("Sumber Footage & Kartu Memori", "Footage Sources & Memory Cards");
        t["SourcesRescan"] = ("Pindai Ulang Semua", "Rescan All Sources");
        t["SourcesRemovableSection"] = ("PERANGKAT KARTU MEMORI / USB TERDETEKSI", "DETECTED MEMORY CARDS & USB DRIVES");
        t["SourcesNoSdCard"] = ("Tidak ada kartu memori terdeteksi. Colokkan SD Card / MicroSD drone untuk pemindaian otomatis.", "No memory card detected. Insert a drone SD / MicroSD card for automatic scanning.");
        t["SourcesStagingSection"] = ("BUFFER STAGING PC (QUICK OFFLOAD - CABUT SD CEPAT)", "PC STAGING BUFFER (QUICK OFFLOAD - FAST EJECT)");
        t["SourcesActiveBufferColon"] = ("Antrean Buffer Aktif: ", "Active Buffer Queue: ");
        t["SourcesWatchedSection"] = ("FOLDER LOKAL PANTAUAN", "WATCHED LOCAL FOLDERS");
        t["SourcesAddFolder"] = ("Tambah Folder Lokal", "Add Local Folder");
        t["SourcesChangeStaging"] = ("Ubah Folder Buffer", "Change Buffer Folder");
        t["SourcesAutoCleanStaging"] = ("Hapus otomatis salinan di Staging PC segera setelah MD5 Google Drive terverifikasi cocok", "Automatically clean PC staging copy once Google Drive MD5 checksum matches");
        t["SourcesRemoveWatchedTip"] = ("Hapus dari daftar pantauan", "Remove from watched folders");
        t["WatchedFolderSummaryFormat"] = ("{0} klip ({1} di Cloud, {2} belum upload)", "{0} clips ({1} in Cloud, {2} not uploaded)");
        t["RemovableDriveDefaultFormat"] = ("Drive Lepasan ({0})", "Removable Drive ({0})");
        t["FileCountSizeFormat"] = ("{0} file ({1})", "{0} files ({1})");
        t["FileCountSizeSingleFormat"] = ("{0} file ({1})", "{0} file ({1})");

        // Transfers / Sync Queue Page & Floating Widgets
        t["TransfersHeader"] = ("Antrean Sinkronisasi Cloud", "Cloud Sync Queue");
        t["TransfersActiveSpeedLabel"] = ("KECEPATAN UPLOAD AKTIF", "ACTIVE UPLOAD SPEED");
        t["TransfersQueueProgressLabel"] = ("PROGRESS ANTREAN", "QUEUE PROGRESS");
        t["TransfersEtaLabel"] = ("ESTIMASI SELESAI", "ESTIMATED COMPLETION");
        t["TransfersPauseAll"] = ("Jeda Semua", "Pause All");
        t["TransfersResumeAll"] = ("Lanjutkan Semua", "Resume All");
        t["TransfersClearDone"] = ("Bersihkan Riwayat Selesai", "Clear Completed");
        t["TransfersRetryAllFailed"] = ("Coba Lagi Semua Gagal", "Retry All Failed");
        t["TransfersDiagBtn"] = ("Log Error & Diagnostik", "Error & Diagnostic Logs");
        t["TransfersDiagTip"] = ("Lihat dan salin catatan lengkap error & retry Google Drive", "View and copy full Google Drive error & retry logs");
        t["TransfersSpeedLimit"] = ("Batas Kecepatan", "Speed Limit");
        t["SpeedUnlimited"] = ("Tanpa Batas", "Unlimited");
        t["TransfersTabActive"] = ("Sedang Berjalan & Antrean", "Running & Queued");
        t["TransfersTabCompleted"] = ("Selesai & Terverifikasi MD5", "Completed & MD5 Verified");
        t["TransfersTabFailed"] = ("Gagal", "Failed");
        t["BtnCopyError"] = ("Salin Error", "Copy Error");
        t["TooltipCopyJobError"] = ("Salin detail lengkap error ke Clipboard", "Copy full error details to Clipboard");
        t["TooltipRetryJob"] = ("Coba upload ulang file ini", "Retry uploading this file");
        t["TooltipCancelJob"] = ("Batalkan / Hapus dari antrean", "Cancel / Remove from queue");
        t["LinkViewFullLog"] = ("Lihat Log Lengkap", "View Full Log");

        // Queue / Scan / Copy Live Telemetry Strings
        t["ScanSourcesStatus"] = ("Memindai sumber footage...", "Scanning footage sources...");
        t["ScanVerifyDuplicatesFormat"] = ("Memverifikasi MD5 kandidat duplikat ({0} file)...", "Verifying MD5 of duplicate candidates ({0} files)...");
        t["ScanVerifyProgressFormat"] = ("Memverifikasi MD5 ({0}/{1}): {2}", "Verifying MD5 ({0}/{1}): {2}");
        t["ScanStoppedToastFormat"] = ("Pemindaian terhenti: {0}", "Scan interrupted: {0}");
        t["NoActiveQueue"] = ("Tidak ada antrean aktif", "No active queue");
        t["PendingFailedSummaryFormat"] = ("{0} klip tertunda (klik Coba Lagi)", "{0} clip(s) failed (click Retry)");
        t["QueueDoneSummaryFormat"] = ("Selesai ({0})", "Completed ({0})");
        t["ActionNeeded"] = ("Perlu tindakan", "Action needed");
        t["VerifyingMd5Short"] = ("Memverifikasi MD5...", "Verifying MD5...");
        t["MeasuringSpeed"] = ("Mengukur kecepatan...", "Measuring speed...");
        t["StatusDone"] = ("Selesai", "Done");
        t["StatusFailed"] = ("Gagal", "Failed");
        t["StatusStopped"] = ("Terhenti", "Stopped");
        t["StatusCancelled"] = ("Dibatalkan", "Cancelled");
        t["StatusVerified"] = ("Terverifikasi", "Verified");

        t["UploadWidgetDefaultHeader"] = ("Sinkronisasi Cloud", "Cloud Sync");
        t["UploadWidgetWaiting"] = ("Menunggu antrean...", "Waiting in queue...");
        t["StageInQueue"] = ("Dalam antrean", "Queued");
        t["StageWaitingRetry"] = ("Menunggu giliran ulang...", "Queued for retry...");
        t["UploadPreparingHeaderFormat"] = ("Menyiapkan upload ({0} klip)", "Preparing upload ({0} clips)");
        t["Stage1PreparingSession"] = ("Tahap 1/3: Menyiapkan sesi transfer...", "Step 1/3: Preparing transfer session...");
        t["ElapsedFormat"] = ("Berjalan {0}", "Elapsed {0}");
        t["TargetEmailFormat"] = ("Target: {0}", "Target: {0}");
        t["TargetEmailWithSrtFormat"] = ("Target: {0}  |  + Telemetri .SRT", "Target: {0}  |  + .SRT Telemetry");
        t["ToastConnectAccountFirst"] = ("Hubungkan minimal satu Akun Google Drive terlebih dahulu di menu Akun Google Drive.", "Connect at least one Google Drive account first in Google Drive Accounts.");
        t["ToastAllSelectedAlreadySynced"] = ("Semua klip yang dipilih sudah aman ter-upload di Google Drive.", "All selected clips are already safely backed up on Google Drive.");
        t["StagePausedResumable"] = ("Dijeda (siap dilanjutkan dari segmen terakhir)", "Paused (ready to resume from last segment)");
        t["UploadPausedHeaderFormat"] = ("Upload Dijeda ({0} tersisa)", "Upload Paused ({0} remaining)");
        t["StagePausedByUser"] = ("Dijeda sementara oleh pengguna", "Paused by user");
        t["QuickOffloadHeaderFormat"] = ("Quick Offload ke PC ({0}/{1})", "Quick Offload to PC ({0}/{1})");
        t["StageCopyingSdToPc"] = ("Menyalin dari kartu memori ke buffer PC...", "Copying from memory card to PC buffer...");
        t["StageStagedReady"] = ("Tersimpan di buffer PC, siap upload", "Saved in PC buffer, ready to upload");
        t["ToastQuickOffloadDone"] = ("Quick Offload selesai! Kartu memori sekarang aman untuk dilepas.", "Quick Offload complete! Your memory card is now safe to eject.");
        t["ToastCancelStagedPreservedFormat"] = ("Upload {0} dibatalkan. Salinan staging tetap dilindungi di: {1}", "Upload for {0} cancelled. Staged copy safely preserved at: {1}");
        t["ErrTargetAccountMissing"] = ("Akun Google Drive tujuan tidak ditemukan.", "Target Google Drive account was not found.");
        t["UploadHeaderProgressFormat"] = ("Meng-upload {0} dari {1} klip", "Uploading {0} of {1} clips");
        t["Stage1HashingMd5"] = ("Tahap 1/3: Menghitung sidik jari MD5 lokal...", "Step 1/3: Computing local MD5 checksum...");
        t["Stage1HashingMd5PctFormat"] = ("Tahap 1/3: Menghitung sidik jari MD5 lokal ({0}%)...", "Step 1/3: Computing local MD5 checksum ({0}%)...");
        t["Stage2ConnectingDrive"] = ("Tahap 2/3: Menghubungkan sesi Google Drive...", "Step 2/3: Connecting Google Drive session...");
        t["Stage2PreparingResumable"] = ("Tahap 2/3: Menyiapkan sesi Resumable Google Drive...", "Step 2/3: Preparing Google Drive resumable session...");
        t["Stage2PreparingFolder"] = ("Tahap 2/3: Menyiapkan folder di Google Drive...", "Step 2/3: Preparing folder on Google Drive...");
        t["Stage2PrefixFormat"] = ("Tahap 2/3: {0}", "Step 2/3: {0}");
        t["Stage2StreamingChunkFormat"] = ("Tahap 2/3: Streaming ke Google Drive  |  Segmen {0}/{1}", "Step 2/3: Streaming to Google Drive  |  Segment {0}/{1}");
        t["Stage3UploadingSrt"] = ("Tahap 3/3: Mengunggah file telemetri pendamping (.SRT)...", "Step 3/3: Uploading companion telemetry (.SRT)...");
        t["Stage3VerifyingMd5"] = ("Tahap 3/3: Memverifikasi sidik jari MD5 di server Google...", "Step 3/3: Verifying MD5 checksum on Google server...");
        t["Stage3PrefixFormat"] = ("Tahap 3/3: {0}", "Step 3/3: {0}");
        t["StageCompletedVerified"] = ("Selesai & Terverifikasi MD5 100%", "Completed & 100% MD5 Verified");
        t["StageVerified100"] = ("Terverifikasi MD5 100%", "100% MD5 Verified");
        t["StageProcessingTransfer"] = ("Memproses transfer...", "Processing transfer...");
        t["EtaAlmostDone"] = ("Hampir selesai...", "Almost done...");
        t["EtaHoursMinutesFormat"] = ("ETA ~{0}j {1}m", "ETA ~{0}h {1}m");
        t["EtaMinutesSecondsFormat"] = ("ETA ~{0}m {1:D2}d", "ETA ~{0}m {1:D2}s");
        t["EtaSecondsFormat"] = ("ETA ~{0} dtk", "ETA ~{0}s");
        t["StageFailedActionHint"] = ("Gagal — klik Salin Error atau Coba Lagi", "Failed — click Copy Error or Retry");
        t["UploadErrorHeader"] = ("Upload mengalami kendala", "Upload encountered an issue");
        t["UploadErrorStageHint"] = ("Klik Log Error untuk salin detail atau Coba Lagi", "Click Error Log to copy details or Retry");
        t["UploadAllFinishedHeaderFormat"] = ("{0} klip selesai di-upload", "{0} clip(s) uploaded");
        t["UploadAllMd5Matched"] = ("Seluruh sidik jari MD5 cocok 100%", "All MD5 checksums 100% verified");
        t["UploadSavedSafeInDrive"] = ("Tersimpan aman di Google Drive", "Safely backed up on Google Drive");

        t["CopyWidgetDefaultHeader"] = ("Salin File", "Copy Files");
        t["CopyWidgetPreparing"] = ("Menyiapkan penyalinan...", "Preparing file copy...");
        t["ToastCopyAlreadyRunning"] = ("Proses penyalinan sedang berjalan. Tunggu hingga selesai atau klik Batal.", "A copy operation is already in progress. Wait until it finishes or click Cancel.");
        t["ToastCopyConnectDriveFirst"] = ("Hubungkan akun Google Drive terlebih dahulu untuk mengunduh file yang hanya tersedia di Cloud.", "Connect a Google Drive account first to download Cloud-only files.");
        t["CopyHeaderDownloadAndCopyFormat"] = ("Mengunduh & Menyalin ({0}/{1})", "Downloading & Copying ({0}/{1})");
        t["CopyHeaderCopyingFormat"] = ("Menyalin ({0}/{1})", "Copying ({0}/{1})");
        t["CopySpeedPreparing"] = ("Menyiapkan...", "Preparing...");
        t["CopySpeedDownloading"] = ("Mengunduh...", "Downloading...");
        t["CopySpeedCopying"] = ("Menyalin...", "Copying...");
        t["CopyStageConnectingDrive"] = ("Menghubungkan ke Google Drive...", "Connecting to Google Drive...");
        t["CopyStagePreparingLocal"] = ("Menyiapkan penyalinan file...", "Preparing file copy...");
        t["CopyDestFormat"] = ("Tujuan: {0}", "Destination: {0}");
        t["CopyIssuesCountFormat"] = ("{0} kendala", "{0} issue(s)");
        t["CopyDoneHeaderFormat"] = ("Selesai Disalin ({0} file)", "Copy Complete ({0} files)");
        t["CopyPartialHeaderFormat"] = ("Disalin ({0} berhasil, {1} gagal)", "Copied ({0} succeeded, {1} failed)");
        t["CopyDoneStage"] = ("Seluruh salinan file siap di direktori tujuan", "All copied files are ready in the destination folder");
        t["CopyCancelledHeader"] = ("Penyalinan Dibatalkan", "Copy Cancelled");
        t["CopyCancelledStage"] = ("Operasi dibatalkan oleh pengguna.", "Operation cancelled by user.");
        t["ToastCopyCancelled"] = ("Proses penyalinan file dibatalkan.", "File copy operation cancelled.");
        t["CopyFailedHeader"] = ("Penyalinan Gagal", "Copy Failed");
        t["ToastCopyFailedFormat"] = ("Gagal menyalin file: {0}", "Failed to copy files: {0}");
        t["CopyPartLocalFormat"] = ("{0} disalin", "{0} copied");
        t["CopyPartCloudFormat"] = ("{0} diunduh dari Cloud & disalin", "{0} downloaded from Cloud & copied");
        t["CopyPartAlreadyFormat"] = ("{0} sudah ada di tujuan", "{0} already in destination");
        t["CopyNone"] = ("Tidak ada file yang disalin", "No files were copied");
        t["CopyResultWithErrorsFormat"] = ("{0} ({1} gagal: {2}).", "{0} ({1} failed: {2}).");
        t["CopyResultSuccessFormat"] = ("Berhasil: {0} ke {1}.", "Success: {0} to {1}.");
        t["ToastJobErrorCopiedFormat"] = ("Detail error {0} berhasil disalin ke Clipboard (siap Ctrl+V).", "Error details for {0} copied to Clipboard (ready to Ctrl+V).");
        t["ToastDiagCopied"] = ("Log diagnostik berhasil disalin ke Clipboard (siap Ctrl+V).", "Diagnostic log copied to Clipboard (ready to Ctrl+V).");
    }
}
