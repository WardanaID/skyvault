namespace SkyVault.Core.Localization;

internal static partial class LocalizationCatalog
{
    private static void AddAccountsAndExplorer(Dictionary<string, (string Id, string En)> t)
    {
        // Drive File Explorer Page
        t["ExplorerSelectAccountPlaceholder"] = ("Pilih Akun Google Drive", "Select Google Drive Account");
        t["ExplorerMyDrive"] = ("My Drive", "My Drive");
        t["ExplorerDroneRootBtn"] = ("Folder Utama Drone", "Drone Root Folder");
        t["ExplorerFilterPlaceholder"] = ("Filter nama di folder ini...", "Filter names in this folder...");
        t["ExplorerTipUpFolder"] = ("Naik Satu Folder", "Up One Folder");
        t["ExplorerTipRefresh"] = ("Muat Ulang Folder", "Refresh Folder");
        t["ExplorerBtnNewFolder"] = ("Folder Baru", "New Folder");
        t["ExplorerBtnUploadFile"] = ("Upload File", "Upload File");
        t["ExplorerBtnDownloadPc"] = ("Unduh ke PC", "Download to PC");
        t["ExplorerBtnRename"] = ("Ganti Nama", "Rename");
        t["ExplorerBtnDelete"] = ("Hapus", "Delete");
        t["ExplorerTipOpenWeb"] = ("Buka di Browser Google Drive", "Open in Google Drive Browser");
        t["ExplorerColName"] = ("NAMA FILE / FOLDER (Klik ganda folder untuk membuka)", "FILE / FOLDER NAME (Double-click folder to open)");
        t["ExplorerColSize"] = ("UKURAN", "SIZE");
        t["ExplorerColModified"] = ("TERAKHIR DIUBAH", "LAST MODIFIED");
        t["ExplorerColMd5"] = ("MD5 CHECKSUM", "MD5 CHECKSUM");
        t["ExplorerNoAccountTitle"] = ("Belum ada akun Google Drive tertaut", "No Google Drive account linked yet");
        t["ExplorerNoAccountBtn"] = ("Hubungkan Akun Google Drive", "Connect Google Drive Account");
        t["ExplorerEmptyFolder"] = ("Folder ini masih kosong.", "This folder is empty.");
        t["ExplorerLoadingFolderFormat"] = ("Memuat isi folder /{0}...", "Loading folder /{0}...");
        t["ExplorerLoadErrorFormat"] = ("Gagal memuat folder Google Drive: {0}", "Failed to load Google Drive folder: {0}");
        t["ExplorerNewFolderPlaceholder"] = ("Nama folder baru...", "New folder name...");
        t["ExplorerNewFolderTitle"] = ("Buat Folder Baru di Google Drive", "Create New Folder in Google Drive");
        t["ExplorerNewFolderPrimary"] = ("Buat Folder", "Create Folder");
        t["ExplorerCreatingFolderFormat"] = ("Membuat folder '{0}'...", "Creating folder '{0}'...");
        t["ExplorerPickUploadFileTitle"] = ("Pilih File untuk Di-upload ke Folder Ini", "Select File to Upload to This Folder");
        t["ExplorerUploadingInitFormat"] = ("Meng-upload {0} (0%)...", "Uploading {0} (0%)...");
        t["ExplorerUploadingProgressFormat"] = ("Meng-upload {0}: {1:0}% ({2} / {3}){4}", "Uploading {0}: {1:0}% ({2} / {3}){4}");
        t["ExplorerUploadDoneToastFormat"] = ("{0} berhasil di-upload ke /{1}.", "{0} uploaded to /{1}.");
        t["ExplorerUploadFailToastFormat"] = ("Upload gagal: {0}", "Upload failed: {0}");
        t["ExplorerPickDownloadFolderFormat"] = ("Pilih Folder Tujuan Unduh ({0})", "Select Download Folder ({0})");
        t["ExplorerDownloadingInitFormat"] = ("Mengunduh {0}...", "Downloading {0}...");
        t["ExplorerDownloadingProgressFormat"] = ("Mengunduh {0}: {1}{2}", "Downloading {0}: {1}{2}");
        t["ExplorerDownloadDoneToastFormat"] = ("Berhasil mengunduh {0} ke {1}", "Downloaded {0} to {1}");
        t["ExplorerDownloadFailToastFormat"] = ("Gagal mengunduh: {0}", "Download failed: {0}");
        t["ExplorerRenameTitle"] = ("Ganti Nama di Google Drive", "Rename in Google Drive");
        t["ExplorerRenamePrimary"] = ("Simpan Nama", "Save Name");
        t["ExplorerRenamingFormat"] = ("Mengganti nama ke '{0}'...", "Renaming to '{0}'...");
        t["ExplorerDeleteTitle"] = ("Konfirmasi Hapus dari Google Drive", "Confirm Delete from Google Drive");
        t["ExplorerDeleteBodyFormat"] = ("Yakin ingin menghapus '{0}' dari akun {1}?", "Are you sure you want to delete '{0}' from {1}?");
        t["ExplorerDeletePrimary"] = ("Hapus dari Drive", "Delete from Drive");
        t["ExplorerDeletingFormat"] = ("Menghapus '{0}'...", "Deleting '{0}'...");
        t["ExplorerDeletedToastFormat"] = ("'{0}' dihapus dari Google Drive.", "'{0}' deleted from Google Drive.");

        // Accounts Page
        t["AccountsHeader"] = ("Akun Google Drive Multi-Vault", "Multi-Vault Google Drive Accounts");
        t["AccountsSubtitle"] = ("SkyVault mencocokkan MD5 lintas seluruh akun di bawah agar tidak pernah terjadi upload ganda.", "SkyVault cross-checks MD5 checksums across all connected accounts to prevent duplicate uploads.");
        t["AccountsQuotaLabel"] = ("Penyimpanan Google Drive", "Google Drive Storage");
        t["QuotaUsedOnly"] = ("{0} digunakan", "{0} used");
        t["QuotaRemainingShort"] = ("Sisa {0}", "{0} free");
        t["ProviderOneClickVerified"] = ("Rclone (Alternatif)", "Rclone (Alternative)");
        t["ProviderCustomOAuth"] = ("credentials.json", "credentials.json");
        t["BtnOAuthWizard"] = ("Kredensial OAuth", "OAuth Credentials");
        t["BtnCustomOAuthJson"] = ("Hubungkan via credentials.json", "Connect via credentials.json");
        t["BtnAddGoogleAccount"] = ("Tambah Akun Google", "Add Google Account");
        t["BtnConnectOneClick"] = ("Alternatif: Rclone (1-Klik)", "Alternative: Rclone (1-Click)");
        t["TooltipRcloneAlternative"] = ("Opsi cadangan tanpa credentials.json. Memakai kuota publik bersama sehingga lebih sering mengalami gangguan atau koneksi tidak stabil.", "Backup option without credentials.json. Uses a shared public quota, making it more prone to disruptions or instability.");
        t["AccountsRecommendedBadge"] = ("REKOMENDASI UTAMA", "PRIMARY RECOMMENDATION");
        t["AccountsBrowserLoginHint"] = ("Selesaikan login pada jendela browser yang terbuka...", "Complete sign-in in the opened browser window...");
        t["AccountsEmptyTitle"] = ("Hubungkan Google Drive dengan credentials.json", "Connect Google Drive with credentials.json");
        t["AccountsEmptyRecommendation"] = ("Direkomendasikan untuk semua pengguna: gunakan file credentials.json pribadi kamu sendiri agar koneksi jauh lebih stabil, cepat, dan bebas gangguan antrean bersama. Cukup siapkan sekali (~2 menit) dengan panduan langkah demi langkah dan tombol buka langsung ke tiap halaman Google Cloud.", "Recommended for all users: use your own personal credentials.json for a much faster, more stable connection free from shared-queue disruptions. One-time ~2-minute setup with a beginner-friendly step-by-step guide and direct links to every Google Cloud page.");
        t["AccountsQuickFlowStep1"] = ("1. Buat Project", "1. Create Project");
        t["AccountsQuickFlowStep2"] = ("2. Aktifkan Drive API", "2. Enable Drive API");
        t["AccountsQuickFlowStep3"] = ("3. Tambah Test User", "3. Add Test User");
        t["AccountsQuickFlowStep4"] = ("4. Unduh JSON & Login", "4. Download JSON & Sign In");
        t["BtnConnectOneClickNoJson"] = ("Alternatif: Login 1-Klik (Rclone)", "Alternative: 1-Click Sign-In (Rclone)");
        t["BtnUseCustomOAuthFile"] = ("Mulai Setup & Login via credentials.json", "Start Setup & Sign In via credentials.json");
        t["AccountsRcloneWarningNote"] = ("Catatan: Metode 1-Klik (Rclone) memakai kuota publik bersama sehingga lebih sering mengalami gangguan, antrean padat, dan koneksi kurang stabil. Sebaiknya gunakan credentials.json.", "Note: 1-Click (Rclone) relies on a shared public quota and is more prone to disruptions, queue limits, and unstable connections. Using credentials.json is strongly recommended.");
        t["BtnUpgradeToJson"] = ("Pindah ke credentials.json", "Switch to credentials.json");
        t["AccountsRcloneUpgradeNotice"] = ("Akun ini memakai Rclone yang lebih rentan gangguan. Klik \"Pindah ke credentials.json\" untuk beralih ke jalur pribadi yang stabil tanpa menghapus data atau indeks.", "This account uses Rclone, which is more prone to disruptions. Click \"Switch to credentials.json\" to upgrade in-place to a stable personal connection without losing files or index.");
        t["BtnSetActiveTarget"] = ("Jadikan Target Upload", "Set Active Target");
        t["BtnSyncCloudIndex"] = ("Sinkronkan Indeks", "Sync Cloud Index");
        t["BtnChangeRootFolder"] = ("Ubah Folder Utama", "Change Root Folder");
        t["BtnRenameFolder"] = ("Ubah Nama Folder", "Rename Folder");
        t["TooltipDisconnectAccount"] = ("Putuskan akun ini", "Disconnect this account");
        t["AccountsDroneRootPrefix"] = ("Folder Utama Drone: /", "Drone Root Folder: /");
        t["AccountsIndexedClipsSuffix"] = (" klip terdata di indeks lokal", " clips in local index");
        t["AccountsOpeningBrowser"] = ("Membuka browser... Pilih akun Google kamu dan klik Izinkan (Allow).", "Opening browser... Choose your Google account and click Allow.");
        t["ToastAccountConnectedIndexingFormat"] = ("Akun {0} berhasil terhubung! Mengindeks isi Google Drive di latar belakang...", "Account {0} connected! Indexing Google Drive contents in the background...");
        t["ToastAccountIndexReadyFormat"] = ("Indeks {0} siap ({1} file terdata).", "Index for {0} ready ({1} files indexed).");
        t["ToastAccountIndexDelayedFormat"] = ("Indeks awal {0} tertunda: {1}", "Initial index for {0} delayed: {1}");
        t["ToastOneClickLoginFailedFormat"] = ("Login 1-Klik dibatalkan atau gagal: {0}", "1-Click sign-in cancelled or failed: {0}");
        t["ToastActiveAccountSetFormat"] = ("{0} ditetapkan sebagai target upload aktif.", "{0} set as the active upload target.");
        t["AccountsSyncingIndexFormat"] = ("Menyinkronkan indeks MD5 dari {0}...", "Syncing MD5 index from {0}...");
        t["ToastIndexSyncDoneFormat"] = ("Sinkronisasi selesai: {0} file terindeks dari {1}.", "Sync complete: {0} files indexed from {1}.");
        t["ToastIndexSyncFailedFormat"] = ("Sinkronisasi indeks gagal: {0}", "Index sync failed: {0}");
        t["AccountsChangeRootPlaceholder"] = ("Misal: SkyVault Drone Footage", "e.g. SkyVault Drone Footage");
        t["AccountsChangeRootTitle"] = ("Ubah Folder Utama Drone di Google Drive", "Change Drone Root Folder on Google Drive");
        t["AccountsChangeRootPrimary"] = ("Simpan & Sinkronkan", "Save & Sync");
        t["AccountsIndexingFolderFormat"] = ("Mengindeks /{0} pada {1}...", "Indexing /{0} on {1}...");
        t["ToastRootFolderChangedFormat"] = ("Folder utama diubah ke /{0}.", "Root folder changed to /{0}.");
        t["ToastRootFolderFailedFormat"] = ("Gagal mengatur folder utama: {0}", "Failed to update root folder: {0}");
        t["ToastAccountDisconnectedFormat"] = ("Akun {0} dilepaskan dari SkyVault.", "Account {0} disconnected from SkyVault.");
    }
}
