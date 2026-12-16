namespace SkyVault.Core.Localization;

internal static partial class LocalizationCatalog
{
    private static void AddViewerAndFavorites(Dictionary<string, (string Id, string En)> t)
    {
        // Media Viewer Overlay
        t["ViewerBack"] = ("Kembali ke Linimasa", "Back to Timeline");
        t["ViewerBackShort"] = ("Kembali", "Back");
        t["ViewerSourceProxy"] = ("Proxy Cepat (.LRF)", "Fast Proxy (.LRF)");
        t["ViewerSourceOriginal"] = ("Resolusi Asli", "Original Resolution");
        t["ViewerQualityTooltip"] = ("Pilih Kualitas Pemutaran / Streaming Cloud", "Select Playback / Cloud Streaming Quality");
        t["ViewerHudToggle"] = ("HUD Telemetri", "Telemetry HUD");
        t["ViewerOpenDrive"] = ("Buka di Google Drive", "Open in Google Drive");
        t["ViewerOpenDriveShort"] = ("Buka di Drive", "Open in Drive");
        t["ViewerInfoTooltip"] = ("Detail & Checksum", "Details & Checksum");
        t["ViewerConnectingStream"] = ("Menghubungkan stream langsung dari Google Drive...", "Connecting direct stream from Google Drive...");
        t["ViewerPrevTooltip"] = ("Media Sebelumnya (Panah Kiri)", "Previous Media (Left Arrow)");
        t["ViewerNextTooltip"] = ("Media Berikutnya (Panah Kanan)", "Next Media (Right Arrow)");
        t["ViewerDetailsHeader"] = ("DETAIL & VERIFIKASI INTEGRITAS", "INTEGRITY & FILE DETAILS");
        t["ViewerMediaInfoHeader"] = ("Informasi Media", "Media Information");
        t["ViewerStorageLocationHeader"] = ("Lokasi Penyimpanan", "Storage Locations");
        t["ViewerMd5Header"] = ("Sidik Jari MD5 Checksum", "MD5 Checksum Fingerprint");
        t["ViewerChecksumMatch"] = ("MD5 Checksum Cocok 100%", "100% MD5 Checksum Verified");
        t["ViewerSafeInAccountFormat"] = ("Aman di {0}", "Backed up in {0}");
        t["ViewerStatusSynced"] = ("Tersinkron", "Synced");
        t["ViewerStatusSyncedTipFormat"] = ("Tersinkron di {0}", "Synced in {0}");
        t["ViewerFavoriteAdd"] = ("Tambahkan ke Favorit", "Add to Favorites");
        t["ViewerFavoriteActive"] = ("Difavoritkan", "Favorited");
        t["ViewerFavoriteRemoveTip"] = ("Hapus dari Favorit", "Remove from Favorites");
        t["ViewerTagsSectionHeader"] = ("Favorit & Tag", "Favorites & Tags");
        t["ViewerTagsLabel"] = ("Tag", "Tags");
        t["ViewerTagPlaceholder"] = ("Ketik tag custom atau pilih...", "Type custom tag or pick...");
        t["ViewerTagAddTooltip"] = ("Tambahkan tag", "Add tag");
        t["ViewerTagButtonTooltip"] = ("Kelola Tag Footage", "Manage Footage Tags");
        t["ViewerTagEmptyHint"] = ("Belum ada tag. Ketik tag custom atau pilih dari daftar.", "No tags yet. Type a custom tag or pick from suggestions.");
        t["ViewerTagRemoveTooltip"] = ("Hapus tag", "Remove tag");
        t["ViewerTagFlyoutTitle"] = ("Tag Footage", "Footage Tags");

        // Favorites & Tags Page
        t["FavoritesPageTitle"] = ("Favorit & Tag", "Favorites & Tags");
        t["FavoritesFilterAllLabeled"] = ("Semua Berlabel", "All Labeled");
        t["FavoritesFilterOnlyFavorites"] = ("Favorit", "Favorites");
        t["FavoritesFilterOnlyTagged"] = ("Dengan Tag", "Tagged");
        t["FavoritesAllTagsPill"] = ("Semua Tag", "All Tags");
        t["FavoritesStatsFormat"] = ("{0} footage berlabel  •  {1} favorit  •  {2} tag", "{0} labeled clips  •  {1} favorites  •  {2} tags");
        t["FavoritesEmptyTitle"] = ("Belum Ada Footage Favorit atau Bertag", "No Favorited or Tagged Footage Yet");
        t["FavoritesEmptyDesc"] = ("Buka footage di pemutar media lalu klik tombol Favorit atau tambahkan Tag di samping judul maupun pada sidebar detail footage.", "Open any footage in the media viewer and click the Favorite button or add Tags beside the title or in the details sidebar.");
        t["FavoritesEmptyFilteredTitle"] = ("Tidak Ada Footage yang Cocok", "No Matching Footage");
        t["FavoritesEmptyFilteredDesc"] = ("Ubah filter label, tag, jenis media, atau kata kunci pencarian untuk melihat footage lainnya.", "Adjust the label filter, tag, media type, or search query to view other footage.");
        t["FavoritesBtnOpenTimeline"] = ("Buka Linimasa", "Open Timeline");
        t["FavoritesBtnResetFilter"] = ("Reset Filter", "Reset Filters");
        t["ToastFavoriteAdded"] = ("Ditambahkan ke Favorit.", "Added to Favorites.");
        t["ToastFavoriteRemoved"] = ("Dihapus dari Favorit.", "Removed from Favorites.");
        t["ToastTagAddedFormat"] = ("Tag '{0}' ditambahkan.", "Tag '{0}' added.");
        t["ToastTagRemovedFormat"] = ("Tag '{0}' dihapus.", "Tag '{0}' removed.");
        t["ViewerCapturedPrefix"] = ("Diambil", "Captured");
        t["ViewerLocationPrefix"] = ("Lokasi", "Location");
        t["ViewerNotOnSdStreamCloud"] = ("Tidak ada di kartu memori (Diputar langsung dari Cloud)", "Not on memory card (Streaming directly from Cloud)");
        t["ViewerNotUploadedYet"] = ("Belum di-upload ke Google Drive", "Not uploaded to Google Drive yet");
        t["ViewerLocalMd5Label"] = ("Lokal", "Local");
        t["ViewerComputedOnSync"] = ("Dihitung saat sync", "Computed during sync");
        t["ViewerQualityLocalProxy"] = ("Proxy Cepat (.LRF / .LRV)", "Fast Proxy (.LRF / .LRV)");
        t["ViewerQualityLocalOrig"] = ("Resolusi Asli (.MP4 / .MOV)", "Original Resolution (.MP4 / .MOV)");
        t["ViewerQualityStreamAuto"] = ("Stream: Otomatis (Adaptif)", "Stream: Auto (Adaptive)");
        t["ViewerQualityStreamSaver"] = ("Stream: Hemat Data (-95%)", "Stream: Data Saver (-95%)");
        t["ViewerQualityStreamStandard"] = ("Stream: Standar (Buffer Ekstra)", "Stream: Standard (Extra Buffer)");
        t["ViewerQualityStreamOriginal"] = ("Stream: Asli (Raw 2.7K / 4K)", "Stream: Original (Raw 2.7K / 4K)");
        t["ViewerLoadingFullPhoto"] = ("Memuat foto resolusi penuh dari Google Drive...", "Loading full-resolution photo from Google Drive...");
        t["ViewerSourceAccountDisconnected"] = ("Akun Google Drive sumber tidak terhubung.", "Source Google Drive account is not connected.");
        t["ViewerDriveIdNotSynced"] = ("ID berkas Google Drive belum tersinkron penuh — silakan klik Sinkronkan Indeks di menu Akun.", "Google Drive file ID is not fully synced — click Sync Cloud Index in Accounts.");
        t["ViewerConnectingAccountStreamFormat"] = ("Menghubungkan stream dari Google Drive ({0})...", "Connecting stream from Google Drive ({0})...");
        t["ViewerPlayingCloudProxyFormat"] = ("Memutar Proxy Ringan Cloud ({0})...", "Playing Lightweight Cloud Proxy ({0})...");
        t["ViewerMeasuringNetSpeed"] = ("Mengukur kecepatan jaringan & menyiapkan buffer Cloud...", "Measuring network speed & preparing Cloud buffer...");
        t["ViewerPreparingAdaptiveBufferFormat"] = ("Menyiapkan buffer adaptif... {0}%", "Preparing adaptive buffer... {0}%");
        t["ViewerAutoDataSaverReasonFormat"] = ("Koneksi ({0}/s) di bawah bitrate asli — Mode Hemat Data Aktif", "Connection ({0}/s) below native bitrate — Data Saver Mode Active");
        t["ViewerLoadingSmoothBufferFormat"] = ("Memuat buffer halus ({0})... {1}%", "Loading smooth buffer ({0})... {1}%");
        t["ViewerStreamingOriginalFormat"] = ("Streaming kualitas asli ({0}) dari Google Drive...", "Streaming original quality ({0}) from Google Drive...");
        t["ViewerStreamErrorFormat"] = ("Gagal menyiapkan stream Cloud: {0}", "Failed to prepare Cloud stream: {0}");
        t["ViewerPreparingDataSaver"] = ("Menyiapkan stream Hemat Data (-95% kuota)...", "Preparing Data Saver stream (-95% data)...");
        t["ViewerDataSaverActiveFormat"] = ("Mode Hemat Data Aktif ({0} vs {1}, hemat {2}%)", "Data Saver Mode Active ({0} vs {1}, saves {2}%)");
        t["ViewerGpsUnavailable"] = ("GPS: Tidak tersedia", "GPS: Unavailable");
    }
}
