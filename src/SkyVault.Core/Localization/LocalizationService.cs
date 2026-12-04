using CommunityToolkit.Mvvm.ComponentModel;

namespace SkyVault.Core.Localization;

public sealed class LocalizationService : ObservableObject
{
    public static LocalizationService Instance { get; } = new();

    private string _languageCode = "id-ID";

    private static readonly Dictionary<string, (string Id, string En)> Translations = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AppName"] = ("SkyVault", "SkyVault"),
        ["NavTimeline"] = ("Linimasa", "Timeline"),
        ["NavSources"] = ("Sumber & Kartu SD", "Sources & SD Cards"),
        ["NavTransfers"] = ("Antrean Sinkronisasi", "Sync Queue"),
        ["NavDriveExplorer"] = ("Manajer File Drive", "Drive File Explorer"),
        ["NavAccounts"] = ("Akun Google Drive", "Google Drive Accounts"),
        ["NavSettings"] = ("Pengaturan", "Settings"),

        ["SearchPlaceholder"] = ("Cari tanggal, lokasi, DJI_0042, atau akun...", "Search date, location, DJI_0042, or account..."),
        ["ActiveUploadTarget"] = ("TARGET UPLOAD AKTIF", "ACTIVE UPLOAD TARGET"),
        ["StagingBuffer"] = ("BUFFER STAGING PC", "PC STAGING BUFFER"),

        ["FilterAll"] = ("Semua", "All"),
        ["FilterPending"] = ("Belum Di-upload", "Not Uploaded"),
        ["FilterSynced"] = ("Sudah di Cloud", "Backed Up in Cloud"),
        ["FilterOnSd"] = ("Di Kartu Memori", "On Memory Card"),

        ["MediaAll"] = ("Semua Media", "All Media"),
        ["MediaVideo"] = ("Video (.MP4/.MOV)", "Videos (.MP4/.MOV)"),
        ["MediaPhoto"] = ("Foto & RAW (.JPG/.DNG)", "Photos & RAW (.JPG/.DNG)"),
        ["AccountAll"] = ("Semua Akun Drive", "All Drive Accounts"),

        ["SdDetectedTitle"] = ("Kartu Memori Drone Terdeteksi", "Drone Memory Card Detected"),
        ["SessionLabelPlaceholder"] = ("Label sesi/lokasi (mis. Pantai Melasti)", "Session/location label (e.g. Melasti Beach)"),
        ["BtnSyncNew"] = ("Sync Klip Baru", "Sync New Clips"),
        ["BtnQuickOffload"] = ("Quick Offload ke PC", "Quick Offload to PC"),
        ["BtnCopyTo"] = ("Salin ke", "Copy to"),
        ["CopyToDialogTitle"] = ("Pilih Direktori Tujuan Penyalinan", "Select Destination Folder"),
        ["BtnFreeUpSpace"] = ("Kosongkan Ruang", "Free Up Space"),
        ["BtnSelectAllGroup"] = ("Pilih Satu Hari", "Select Day"),

        ["BadgeLocalOnly"] = ("Belum Upload", "Not Uploaded"),
        ["BadgeSyncedBoth"] = ("Aman (SD + Cloud)", "Safe (SD + Cloud)"),
        ["BadgeCloudOnly"] = ("Tersimpan di Cloud", "Saved in Cloud"),
        ["BadgeStaging"] = ("Menyalin ke PC", "Offloading to PC"),
        ["BadgeUploading"] = ("Meng-upload", "Uploading"),
        ["BadgePaused"] = ("Dijeda", "Paused"),
        ["BadgeError"] = ("Perlu Perhatian", "Needs Attention"),

        ["EmptyTimelineTitle"] = ("Belum Ada Footage Terindeks", "No Footage Indexed Yet"),
        ["EmptyTimelineDesc"] = ("Colokkan kartu memori drone, tambahkan folder lokal di menu Sumber, atau hubungkan akun Google Drive untuk melihat linimasa terpadu.", "Insert a drone memory card, add a local folder in Sources, or connect a Google Drive account to view your unified timeline."),

        ["ViewerBack"] = ("Kembali ke Linimasa", "Back to Timeline"),
        ["ViewerSourceProxy"] = ("Proxy Cepat (.LRF)", "Fast Proxy (.LRF)"),
        ["ViewerSourceOriginal"] = ("Resolusi Asli", "Original Resolution"),
        ["ViewerHudToggle"] = ("HUD Telemetri", "Telemetry HUD"),
        ["ViewerOpenDrive"] = ("Buka di Google Drive", "Open in Google Drive"),
        ["ViewerDetailsHeader"] = ("DETAIL & VERIFIKASI INTEGRITAS", "INTEGRITY & FILE DETAILS"),
        ["ViewerChecksumMatch"] = ("MD5 Checksum Cocok 100%", "100% MD5 Checksum Verified"),

        ["SourcesHeader"] = ("Sumber Footage & Kartu Memori", "Footage Sources & Memory Cards"),
        ["SourcesRescan"] = ("Pindai Ulang Semua", "Rescan All Sources"),
        ["SourcesRemovableSection"] = ("PERANGKAT KARTU MEMORI / USB TERDETEKSI", "DETECTED MEMORY CARDS & USB DRIVES"),
        ["SourcesNoSdCard"] = ("Tidak ada kartu memori terdeteksi. Colokkan SD Card / MicroSD drone untuk pemindaian otomatis.", "No memory card detected. Insert a drone SD / MicroSD card for automatic scanning."),
        ["SourcesStagingSection"] = ("BUFFER STAGING PC (QUICK OFFLOAD - CABUT SD CEPAT)", "PC STAGING BUFFER (QUICK OFFLOAD - FAST EJECT)"),
        ["SourcesWatchedSection"] = ("FOLDER LOKAL PANTAUAN", "WATCHED LOCAL FOLDERS"),
        ["SourcesAddFolder"] = ("Tambah Folder Lokal", "Add Local Folder"),
        ["SourcesChangeStaging"] = ("Ubah Folder Buffer", "Change Buffer Folder"),
        ["SourcesAutoCleanStaging"] = ("Hapus otomatis salinan di Staging PC segera setelah MD5 Google Drive terverifikasi cocok", "Automatically clean PC staging copy once Google Drive MD5 checksum matches"),

        ["TransfersHeader"] = ("Antrean Sinkronisasi Cloud", "Cloud Sync Queue"),
        ["TransfersPauseAll"] = ("Jeda Semua", "Pause All"),
        ["TransfersResumeAll"] = ("Lanjutkan Semua", "Resume All"),
        ["TransfersClearDone"] = ("Bersihkan Riwayat Selesai", "Clear Completed"),
        ["TransfersSpeedLimit"] = ("Batas Kecepatan", "Speed Limit"),
        ["SpeedUnlimited"] = ("Tanpa Batas", "Unlimited"),

        ["AccountsHeader"] = ("Akun Google Drive Multi-Vault", "Multi-Vault Google Drive Accounts"),
        ["AccountsSubtitle"] = ("SkyVault mencocokkan MD5 lintas seluruh akun di bawah agar tidak pernah terjadi upload ganda.", "SkyVault cross-checks MD5 checksums across all connected accounts to prevent duplicate uploads."),
        ["AccountsQuotaLabel"] = ("Penyimpanan Google Drive", "Google Drive Storage"),
        ["QuotaUsedOnly"] = ("{0} digunakan", "{0} used"),
        ["QuotaRemainingShort"] = ("Sisa {0}", "{0} free"),
        ["BtnOAuthWizard"] = ("Kredensial OAuth", "OAuth Credentials"),
        ["BtnAddGoogleAccount"] = ("Tambah Akun Google", "Add Google Account"),
        ["BtnSetActiveTarget"] = ("Jadikan Target Upload", "Set Active Target"),
        ["BtnSyncCloudIndex"] = ("Sinkronkan Indeks", "Sync Cloud Index"),
        ["BtnChangeRootFolder"] = ("Ubah Folder Utama", "Change Root Folder"),

        ["SettingsHeader"] = ("Pengaturan Aplikasi", "Application Settings"),
        ["SettingsLanguage"] = ("Bahasa Antarmuka", "Interface Language"),
        ["SettingsTheme"] = ("Tema Visual WinUI 3", "WinUI 3 Visual Theme"),
        ["SettingsCompanion"] = ("Aturan File Pendamping Drone", "Drone Companion File Rules"),
        ["SettingsSyncProxy"] = ("Ikut meng-upload file video proxy resolusi rendah (.LRF / .THM) ke Google Drive", "Also upload low-resolution proxy video files (.LRF / .THM) to Google Drive"),
        ["SettingsTray"] = ("Tetap berjalan di System Tray saat jendela ditutup selama ada sinkronisasi aktif", "Keep running in System Tray when window closes during active sync"),
        ["SettingsLiveVerify"] = ("Verifikasi status file langsung ke server Google Drive sebelum menjalankan Free Up Space", "Verify file status live against Google Drive server before executing Free Up Space"),

        ["FreeUpTitle"] = ("Kosongkan Ruang Kartu Memori", "Free Up Memory Card Space"),
        ["FreeUpSafeNotice"] = ("Hanya file dengan kecocokan 100% Ukuran Byte + MD5 Checksum di Google Drive yang dapat dihapus.", "Only files with a strict 100% Byte Size + MD5 Checksum match on Google Drive will be removed."),
        ["FreeUpConfirm"] = ("Hapus File yang Sudah Aman", "Delete Verified Safe Files"),
        ["Cancel"] = ("Batal", "Cancel")
    };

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
                return _languageCode.StartsWith("id", StringComparison.OrdinalIgnoreCase) ? pair.Id : pair.En;
            }
            return key;
        }
    }

    // Strongly-typed properties for WinUI 3 x:Bind compatibility
    public string NavTimeline => this["NavTimeline"];
    public string NavSources => this["NavSources"];
    public string NavTransfers => this["NavTransfers"];
    public string NavDriveExplorer => this["NavDriveExplorer"];
    public string NavAccounts => this["NavAccounts"];
    public string NavSettings => this["NavSettings"];
    public string SearchPlaceholder => this["SearchPlaceholder"];
    public string ActiveUploadTarget => this["ActiveUploadTarget"];
    public string FilterAll => this["FilterAll"];
    public string FilterPending => this["FilterPending"];
    public string FilterSynced => this["FilterSynced"];
    public string FilterOnSd => this["FilterOnSd"];
    public string SessionLabelPlaceholder => this["SessionLabelPlaceholder"];
    public string BtnSyncNew => this["BtnSyncNew"];
    public string BtnQuickOffload => this["BtnQuickOffload"];
    public string BtnCopyTo => this["BtnCopyTo"];
    public string CopyToDialogTitle => this["CopyToDialogTitle"];
    public string BtnFreeUpSpace => this["BtnFreeUpSpace"];
    public string EmptyTimelineTitle => this["EmptyTimelineTitle"];
    public string EmptyTimelineDesc => this["EmptyTimelineDesc"];
    public string SourcesHeader => this["SourcesHeader"];
    public string SourcesRescan => this["SourcesRescan"];
    public string SourcesRemovableSection => this["SourcesRemovableSection"];
    public string SourcesNoSdCard => this["SourcesNoSdCard"];
    public string SourcesStagingSection => this["SourcesStagingSection"];
    public string SourcesWatchedSection => this["SourcesWatchedSection"];
    public string SourcesAddFolder => this["SourcesAddFolder"];
    public string SourcesChangeStaging => this["SourcesChangeStaging"];
    public string SourcesAutoCleanStaging => this["SourcesAutoCleanStaging"];
    public string TransfersHeader => this["TransfersHeader"];
    public string TransfersClearDone => this["TransfersClearDone"];
    public string TransfersSpeedLimit => this["TransfersSpeedLimit"];
    public string AccountsHeader => this["AccountsHeader"];
    public string AccountsSubtitle => this["AccountsSubtitle"];
    public string AccountsQuotaLabel => this["AccountsQuotaLabel"];
    public string BtnOAuthWizard => this["BtnOAuthWizard"];
    public string BtnAddGoogleAccount => this["BtnAddGoogleAccount"];
    public string SettingsHeader => this["SettingsHeader"];
    public string SettingsLanguage => this["SettingsLanguage"];
    public string SettingsTheme => this["SettingsTheme"];
    public string SettingsCompanion => this["SettingsCompanion"];
    public string SettingsSyncProxy => this["SettingsSyncProxy"];
    public string SettingsTray => this["SettingsTray"];
    public string SettingsLiveVerify => this["SettingsLiveVerify"];
}
