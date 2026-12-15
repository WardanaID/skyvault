using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SkyVault.Core.Models;

public enum FootageMediaType
{
    Video,
    Photo,
    RawPhoto
}

public enum FootageSyncStatus
{
    LocalOnly,
    Staging,
    Queued,
    Uploading,
    Paused,
    SyncedBoth,
    CloudOnly,
    Error
}

public enum TimelineFilterMode
{
    All,
    PendingUpload,
    SyncedCloud,
    OnSdCard
}

public enum MediaFilterMode
{
    AllMedia,
    VideosOnly,
    PhotosAndRawOnly
}

public enum FlightMapSourceFilter
{
    All,
    Cloud,
    MemoryCard
}

public enum FavoritesFilterMode
{
    AllLabeled,
    FavoritesOnly,
    TaggedOnly
}

public sealed class TagSummaryItem
{
    public string Name { get; init; } = string.Empty;
    public string NormalizedName { get; init; } = string.Empty;
    public int Count { get; set; }

    public bool HasCount => Count > 0;
    public string CountText => Count > 0 ? Count.ToString() : string.Empty;
    public string DisplayWithCount => Count > 0 ? $"{Name} ({Count})" : Name;

    public override string ToString() => Name;
}

public sealed class FootageLabelSnapshot
{
    public string ItemId { get; set; } = string.Empty;
    public bool IsFavorite { get; set; }
    public List<string> Tags { get; set; } = [];
    public HashSet<string> LookupKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public bool PendingCloudSync { get; set; }
    public int CloudTagChunks { get; set; }
    public bool HasActiveLabels => IsFavorite || Tags.Count > 0;
}

public sealed class CloudFileLabelMetadata
{
    public string DriveFileId { get; init; } = string.Empty;
    public string AccountId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public string Md5Checksum { get; init; } = string.Empty;
    public bool HasSkyVaultLabelState { get; init; }
    public bool IsFavorite { get; init; }
    public List<string> Tags { get; init; } = [];
    public DateTime UpdatedUtc { get; init; } = DateTime.UnixEpoch;
    public int RawTagChunkCount { get; init; }
}

public sealed class PendingCloudLabelPush
{
    public string ItemId { get; init; } = string.Empty;
    public string DriveFileId { get; init; } = string.Empty;
    public string AccountId { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public bool IsFavorite { get; init; }
    public List<string> Tags { get; init; } = [];
    public DateTime UpdatedUtc { get; init; } = DateTime.UtcNow;
    public int PreviousCloudTagChunks { get; init; }
}

public partial class UnifiedFootageItem : ObservableObject
{
    public UnifiedFootageItem()
    {
        Tags.CollectionChanged += (_, _) => NotifyTagPropertiesChanged();
    }

    public string UniqueKey { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string BaseName { get; set; } = string.Empty;
    public FootageMediaType MediaType { get; set; }
    public long SizeBytes { get; set; }
    public DateTime CaptureTimeLocal { get; set; }
    public string Md5Checksum { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLocalSource))]
    [NotifyPropertyChangedFor(nameof(EffectivePlayablePath))]
    [NotifyPropertyChangedFor(nameof(CanFreeUpSpace))]
    private string? _localFilePath;

    [ObservableProperty]
    private string? _localDriveRoot;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSrt))]
    private string? _localSrtPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProxy))]
    [NotifyPropertyChangedFor(nameof(EffectivePlayablePath))]
    private string? _localProxyPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectivePlayablePath))]
    private string? _stagingFilePath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCloudCopy))]
    [NotifyPropertyChangedFor(nameof(CanFreeUpSpace))]
    private string? _cloudFileId;

    [ObservableProperty]
    private string? _cloudAccountId;

    [ObservableProperty]
    private string? _cloudAccountEmail;

    [ObservableProperty]
    private string? _cloudFolderPath;

    [ObservableProperty]
    private string? _cloudWebViewLink;

    [ObservableProperty]
    private string? _cloudMd5Checksum;

    [ObservableProperty]
    private bool _cloudHasCompanionSrt;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveThumbnailPath))]
    private string? _thumbnailPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveThumbnailPath))]
    private string? _activeHoverFramePath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHoverScrubActive))]
    private double _hoverScrubPercent;

    public string? EffectiveThumbnailPath => !string.IsNullOrWhiteSpace(ActiveHoverFramePath)
        ? ActiveHoverFramePath
        : ThumbnailPath;

    public bool IsHoverScrubActive => HoverScrubPercent > 0.1;

    public int Width { get; set; }
    public int Height { get; set; }
    public long DurationMs { get; set; }
    public double FrameRate { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPendingUpload))]
    [NotifyPropertyChangedFor(nameof(IsActivelyTransferring))]
    [NotifyPropertyChangedFor(nameof(IsSyncedSafe))]
    [NotifyPropertyChangedFor(nameof(CanFreeUpSpace))]
    private FootageSyncStatus _syncStatus;

    [ObservableProperty]
    private double _uploadProgressPercent;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFavoriteOrTags))]
    private bool _isFavorite;

    public ObservableCollection<string> Tags { get; } = [];

    public bool HasTags => Tags.Count > 0;
    public bool HasFavoriteOrTags => IsFavorite || Tags.Count > 0;
    public int TagCount => Tags.Count;
    public string TagsSummaryText => Tags.Count == 0 ? string.Empty : string.Join(", ", Tags);
    public string PrimaryTagBadgeText => Tags.Count switch
    {
        0 => string.Empty,
        1 => Tags[0],
        _ => $"{Tags[0]} +{Tags.Count - 1}"
    };

    public bool HasTag(string? tagName)
    {
        if (string.IsNullOrWhiteSpace(tagName) || Tags.Count == 0) return false;
        string trimmed = tagName.Trim();
        return Tags.Any(t => string.Equals(t, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public void ReplaceTags(IEnumerable<string> newTags)
    {
        Tags.Clear();
        foreach (var tag in newTags)
        {
            if (!string.IsNullOrWhiteSpace(tag))
            {
                Tags.Add(tag);
            }
        }
        NotifyTagPropertiesChanged();
    }

    private void NotifyTagPropertiesChanged()
    {
        OnPropertyChanged(nameof(HasTags));
        OnPropertyChanged(nameof(HasFavoriteOrTags));
        OnPropertyChanged(nameof(TagCount));
        OnPropertyChanged(nameof(TagsSummaryText));
        OnPropertyChanged(nameof(PrimaryTagBadgeText));
    }

    [ObservableProperty]
    private string? _sessionLabel;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGpsCoordinates))]
    private double? _latitude;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGpsCoordinates))]
    private double? _longitude;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLocation))]
    private string? _locationName;

    public bool HasLocation => !string.IsNullOrWhiteSpace(LocationName);

    public bool HasGpsCoordinates =>
        Latitude.HasValue && Longitude.HasValue &&
        !double.IsNaN(Latitude.Value) && !double.IsNaN(Longitude.Value) &&
        Math.Abs(Latitude.Value) <= 90.0 && Math.Abs(Longitude.Value) <= 180.0 &&
        (Math.Abs(Latitude.Value) > 0.0001 || Math.Abs(Longitude.Value) > 0.0001);

    public bool IsRemovableSource { get; set; }

    public bool HasLocalSource => !string.IsNullOrWhiteSpace(LocalFilePath) || !string.IsNullOrWhiteSpace(StagingFilePath);
    public bool HasCloudCopy => !string.IsNullOrWhiteSpace(CloudFileId);
    public bool HasSrt => !string.IsNullOrWhiteSpace(LocalSrtPath) || CloudHasCompanionSrt;
    public bool HasProxy => !string.IsNullOrWhiteSpace(LocalProxyPath);
    public bool IsVideo => MediaType == FootageMediaType.Video;
    public bool IsRaw => MediaType == FootageMediaType.RawPhoto;

    public bool IsPendingUpload => SyncStatus is FootageSyncStatus.LocalOnly or FootageSyncStatus.Error or FootageSyncStatus.Paused;
    public bool IsActivelyTransferring => SyncStatus is FootageSyncStatus.Staging or FootageSyncStatus.Queued or FootageSyncStatus.Uploading;
    public bool IsSyncedSafe => SyncStatus is FootageSyncStatus.SyncedBoth or FootageSyncStatus.CloudOnly;

    public bool CanFreeUpSpace =>
        SyncStatus == FootageSyncStatus.SyncedBoth &&
        !string.IsNullOrWhiteSpace(LocalFilePath) &&
        !string.IsNullOrWhiteSpace(Md5Checksum) &&
        string.Equals(Md5Checksum, CloudMd5Checksum, StringComparison.OrdinalIgnoreCase);

    public string? EffectivePlayablePath =>
        !string.IsNullOrWhiteSpace(LocalProxyPath) && File.Exists(LocalProxyPath) ? LocalProxyPath :
        !string.IsNullOrWhiteSpace(LocalFilePath) && File.Exists(LocalFilePath) ? LocalFilePath :
        !string.IsNullOrWhiteSpace(StagingFilePath) && File.Exists(StagingFilePath) ? StagingFilePath :
        null;

    public string FormattedSize => FormatBytes(SizeBytes);

    public string FormattedDuration
    {
        get
        {
            if (!IsVideo || DurationMs <= 0) return string.Empty;
            var ts = TimeSpan.FromMilliseconds(DurationMs);
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
        }
    }

    public string ResolutionBadge
    {
        get
        {
            if (Width >= 5120) return FrameRate > 0 ? $"5.1K{(int)Math.Round(FrameRate)}" : "5.1K";
            if (Width >= 3840) return FrameRate > 0 ? $"4K{(int)Math.Round(FrameRate)}" : "4K";
            if (Width >= 2560) return FrameRate > 0 ? $"2.7K{(int)Math.Round(FrameRate)}" : "2.7K";
            if (Width >= 1920 && IsVideo) return FrameRate > 0 ? $"1080p{(int)Math.Round(FrameRate)}" : "1080p";
            if (!IsVideo && Width > 0 && Height > 0)
            {
                var mp = Math.Round((Width * (double)Height) / 1_000_000.0);
                return mp >= 1 ? $"{mp:0} MP" : $"{Width}x{Height}";
            }
            return MediaType switch
            {
                FootageMediaType.RawPhoto => "RAW DNG",
                FootageMediaType.Photo => "JPG",
                _ => Path.GetExtension(FileName).TrimStart('.').ToUpperInvariant()
            };
        }
    }

    public string SidecarBadgeText
    {
        get
        {
            var tags = new List<string>(3);
            if (IsRaw) tags.Add("DNG");
            if (HasSrt) tags.Add("SRT");
            if (HasProxy)
            {
                var ext = Path.GetExtension(LocalProxyPath)?.TrimStart('.').ToUpperInvariant();
                tags.Add(string.IsNullOrWhiteSpace(ext) ? "PROXY" : ext);
            }
            return string.Join(" + ", tags);
        }
    }

    public bool HasSidecarBadge => IsRaw || HasSrt || HasProxy;

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unitIndex = 0;
        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }
        return unitIndex >= 3 ? $"{value:0.00} {units[unitIndex]}" : $"{value:0.#} {units[unitIndex]}";
    }
}

public partial class DateTimelineGroup : ObservableObject
{
    public DateOnly Date { get; set; }
    public string DateHeader { get; set; } = string.Empty;
    public string SubHeader { get; set; } = string.Empty;
    public ObservableCollection<UnifiedFootageItem> Items { get; } = [];

    [ObservableProperty]
    private bool _isGroupSelected;

    [ObservableProperty]
    private double _cardWidth = 256;

    [ObservableProperty]
    private double _cardHeight = 192;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLocation))]
    private string _locationSummary = string.Empty;

    public bool HasLocation => !string.IsNullOrWhiteSpace(LocationSummary);

    [ObservableProperty]
    private string _clipCountText = string.Empty;

    [ObservableProperty]
    private FootageSyncStatus _groupSyncStatus = FootageSyncStatus.LocalOnly;

    [ObservableProperty]
    private string _syncTooltipText = string.Empty;

    public int TotalCount => Items.Count;
    public int PendingCount => Items.Count(i => i.IsPendingUpload);
    public int SyncedCount => Items.Count(i => i.IsSyncedSafe);

    public void RefreshMetadata(string languageCode = "id-ID")
    {
        bool isId = languageCode.StartsWith("id", StringComparison.OrdinalIgnoreCase);

        ClipCountText = isId
            ? $"{TotalCount} klip"
            : (TotalCount == 1 ? "1 clip" : $"{TotalCount} clips");
        SubHeader = ClipCountText;

        if (Items.Any(i => i.SyncStatus == FootageSyncStatus.Error))
        {
            GroupSyncStatus = FootageSyncStatus.Error;
        }
        else if (Items.Any(i => i.IsActivelyTransferring))
        {
            GroupSyncStatus = FootageSyncStatus.Uploading;
        }
        else if (TotalCount > 0 && SyncedCount == TotalCount)
        {
            GroupSyncStatus = FootageSyncStatus.SyncedBoth;
        }
        else if (Items.Any(i => i.SyncStatus == FootageSyncStatus.Paused))
        {
            GroupSyncStatus = FootageSyncStatus.Paused;
        }
        else
        {
            GroupSyncStatus = FootageSyncStatus.LocalOnly;
        }

        SyncTooltipText = (TotalCount > 0 && SyncedCount == TotalCount)
            ? (isId ? $"Semua {TotalCount} klip tersinkron di Cloud" : $"All {TotalCount} clips synced in Cloud")
            : (isId ? $"{SyncedCount} di Cloud, {TotalCount - SyncedCount} belum upload" : $"{SyncedCount} in Cloud, {TotalCount - SyncedCount} pending");

        var locations = Items
            .Select(i => i.LocationName?.Trim())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select((s, idx) => (Name: s!, Index: idx))
            .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Min(x => x.Index))
            .Select(g => g.First().Name)
            .ToList();

        LocationSummary = locations.Count switch
        {
            0 => string.Empty,
            1 => locations[0],
            2 => $"{locations[0]}  •  {locations[1]}",
            _ => $"{locations[0]}  •  {locations[1]} (+{locations.Count - 2})"
        };
    }
}

public partial class GoogleAccountProfile : ObservableObject
{
    public string AccountId { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string AuthProvider { get; set; } = "Rclone"; // "Rclone" or "CustomOAuth"

    public bool IsRcloneProvider => string.Equals(AuthProvider, "Rclone", StringComparison.OrdinalIgnoreCase);
    public string ProviderBadgeText => SkyVault.Core.Localization.LocalizationService.Instance[IsRcloneProvider ? "ProviderOneClickVerified" : "ProviderCustomOAuth"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQuotaLimit))]
    [NotifyPropertyChangedFor(nameof(QuotaFreeBytes))]
    [NotifyPropertyChangedFor(nameof(QuotaPercent))]
    [NotifyPropertyChangedFor(nameof(IsNearFull))]
    [NotifyPropertyChangedFor(nameof(FormattedQuotaSummary))]
    private long _quotaUsedBytes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQuotaLimit))]
    [NotifyPropertyChangedFor(nameof(QuotaFreeBytes))]
    [NotifyPropertyChangedFor(nameof(QuotaPercent))]
    [NotifyPropertyChangedFor(nameof(IsNearFull))]
    [NotifyPropertyChangedFor(nameof(FormattedQuotaSummary))]
    private long _quotaTotalBytes;

    [ObservableProperty]
    private string _rootFolderId = string.Empty;

    [ObservableProperty]
    private string _rootFolderName = "SkyVault Drone Footage";

    public string? ChangePageToken { get; set; }

    [ObservableProperty]
    private DateTime? _lastSyncedUtc;

    [ObservableProperty]
    private int _indexedClipCount;

    [ObservableProperty]
    private bool _isActiveUploadTarget;

    public bool HasQuotaLimit => QuotaTotalBytes > 0;

    public long QuotaFreeBytes => QuotaTotalBytes > 0
        ? Math.Max(0L, QuotaTotalBytes - QuotaUsedBytes)
        : 0L;

    public double QuotaPercent => QuotaTotalBytes > 0
        ? Math.Clamp((QuotaUsedBytes * 100.0) / QuotaTotalBytes, 0.0, 100.0)
        : 0.0;

    public bool IsNearFull => HasQuotaLimit && QuotaPercent >= 90.0;

    public string FormattedQuotaSummary
    {
        get
        {
            var loc = SkyVault.Core.Localization.LocalizationService.Instance;
            string usedStr = UnifiedFootageItem.FormatBytes(QuotaUsedBytes);
            if (QuotaTotalBytes > 0)
            {
                string totalStr = UnifiedFootageItem.FormatBytes(QuotaTotalBytes);
                string freeStr = string.Format(loc["QuotaRemainingShort"], UnifiedFootageItem.FormatBytes(QuotaFreeBytes));
                return $"{usedStr} / {totalStr} • {freeStr}";
            }

            return string.Format(loc["QuotaUsedOnly"], usedStr);
        }
    }

    public void NotifyLocalizationChanged()
    {
        OnPropertyChanged(nameof(FormattedQuotaSummary));
        OnPropertyChanged(nameof(ProviderBadgeText));
    }

    /// <summary>
    /// Resolves accurate per-account storage metrics from Google Drive v3 <c>about.storageQuota</c>.
    /// Personal consumer accounts (@gmail.com / @googlemail.com) have an individual <c>limit</c> and <c>usage</c>,
    /// allowing exact remaining space calculation. Organization / Google Workspace pooled accounts report
    /// organization-wide <c>limit</c> and <c>usage</c>, while <c>usageInDrive</c> reflects the individual user's own Drive storage;
    /// for those accounts <c>QuotaTotalBytes</c> is set to 0 so only actual personal Drive usage is displayed.
    /// </summary>
    public static (long QuotaUsedBytes, long QuotaTotalBytes) ResolveStorageQuota(
        string? email,
        long? rawLimit,
        long? rawTotalUsage,
        long? rawUsageInDrive)
    {
        if (IsConsumerPersonalGoogleEmail(email))
        {
            long personalUsed = Math.Max(0L, rawTotalUsage ?? rawUsageInDrive ?? 0L);
            long personalLimit = Math.Max(0L, rawLimit ?? 0L);
            return (personalUsed, personalLimit);
        }

        // Organization / Workspace account (or unresolved placeholder):
        // storageQuota.usage & storageQuota.limit represent organization-wide pooled storage,
        // whereas storageQuota.usageInDrive represents the authenticated user's own Drive usage.
        long userDriveUsed = Math.Max(0L, rawUsageInDrive ?? rawTotalUsage ?? 0L);
        return (userDriveUsed, 0L);
    }

    public static bool IsConsumerPersonalGoogleEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        int atIdx = email.LastIndexOf('@');
        if (atIdx < 0 || atIdx >= email.Length - 1) return false;

        string domain = email[(atIdx + 1)..].Trim();
        return domain.Equals("gmail.com", StringComparison.OrdinalIgnoreCase) ||
               domain.Equals("googlemail.com", StringComparison.OrdinalIgnoreCase);
    }

    public string Initials => !string.IsNullOrWhiteSpace(DisplayName)
        ? DisplayName[..1].ToUpperInvariant()
        : (!string.IsNullOrWhiteSpace(Email) ? Email[..1].ToUpperInvariant() : "G");
}

public sealed class CloudFileRecord
{
    public string DriveFileId { get; set; } = string.Empty;
    public string AccountId { get; set; } = string.Empty;
    public string AccountEmail { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string RelativeFolderPath { get; set; } = string.Empty;
    public string MimeType { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Md5Checksum { get; set; } = string.Empty;
    public DateTime CaptureTimeUtc { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public long DurationMs { get; set; }
    public double FrameRate { get; set; }
    public string? ThumbnailCachePath { get; set; }
    public string? WebViewLink { get; set; }
    public bool HasCompanionSrt { get; set; }
    public bool IsTrashed { get; set; }
}

public sealed class ScannedLocalFootage
{
    public string PrimaryFilePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string BaseName { get; set; } = string.Empty;
    public string SourceRoot { get; set; } = string.Empty;
    public string VolumeId { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public bool IsRemovableDrive { get; set; }
    public FootageMediaType MediaType { get; set; }
    public long SizeBytes { get; set; }
    public long LastWriteUtcTicks { get; set; }
    public DateTime CaptureTimeLocal { get; set; }
    public string Md5Checksum { get; set; } = string.Empty;
    public string? CompanionSrtPath { get; set; }
    public long CompanionSrtBytes { get; set; }
    public string? CompanionProxyPath { get; set; }
    public long CompanionProxyBytes { get; set; }
    public string? CompanionThumbPath { get; set; }
    public long CompanionThumbBytes { get; set; }
}

public partial class RemovableDriveSummary : ObservableObject
{
    public string DriveRoot { get; set; } = string.Empty;
    public string VolumeLabel { get; set; } = string.Empty;
    public string FileSystem { get; set; } = string.Empty;
    public string VolumeSerial { get; set; } = string.Empty;
    public long TotalBytes { get; set; }
    public long UsedBytes { get; set; }
    public long FreeBytes { get; set; }
    public bool IsDroneCard { get; set; }

    [ObservableProperty]
    private int _totalClips;

    [ObservableProperty]
    private int _syncedClips;

    [ObservableProperty]
    private long _syncedBytes;

    [ObservableProperty]
    private int _pendingClips;

    [ObservableProperty]
    private long _pendingBytes;

    public string DisplayTitle => string.IsNullOrWhiteSpace(VolumeLabel)
        ? SkyVault.Core.Localization.LocalizationService.Instance.Format("RemovableDriveDefaultFormat", DriveRoot)
        : $"{VolumeLabel} ({DriveRoot})";

    public void NotifyLocalizationChanged()
    {
        OnPropertyChanged(nameof(DisplayTitle));
    }

    public double UsedPercent => TotalBytes > 0 ? Math.Clamp((UsedBytes * 100.0) / TotalBytes, 0, 100) : 0;
    public string FormattedUsage => $"{UnifiedFootageItem.FormatBytes(UsedBytes)} / {UnifiedFootageItem.FormatBytes(TotalBytes)}";
    public string FormattedPending => $"{PendingClips} ({UnifiedFootageItem.FormatBytes(PendingBytes)})";
    public string FormattedSynced => $"{SyncedClips} ({UnifiedFootageItem.FormatBytes(SyncedBytes)})";
}

public partial class UploadJobRecord : ObservableObject
{
    public string JobId { get; set; } = Guid.NewGuid().ToString("N");
    public string FileName { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public string? CompanionSrtPath { get; set; }
    public string? StagingPath { get; set; }
    public bool UseStaging { get; set; }
    public long SizeBytes { get; set; }
    public string Md5Checksum { get; set; } = string.Empty;
    public string TargetAccountId { get; set; } = string.Empty;
    public string TargetAccountEmail { get; set; } = string.Empty;
    public string SessionLabel { get; set; } = string.Empty;
    public DateTime CaptureTimeLocal { get; set; }
    public string? ResumableSessionUri { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressPercent))]
    [NotifyPropertyChangedFor(nameof(FormattedProgress))]
    [NotifyPropertyChangedFor(nameof(CurrentChunk))]
    private long _bytesSent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFailed))]
    private FootageSyncStatus _status = FootageSyncStatus.Queued;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormattedSpeed))]
    private double _speedBytesPerSec;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorMessage))]
    private string? _errorMessage;

    [ObservableProperty]
    private string? _fullErrorDetails;

    [ObservableProperty]
    private string _stageText = string.Empty;

    [ObservableProperty]
    private string _etaLabel = string.Empty;

    public bool IsFailed => Status == FootageSyncStatus.Error;
    public bool HasErrorMessage => !string.IsNullOrWhiteSpace(ErrorMessage);
    public double ProgressPercent => SizeBytes > 0 ? Math.Clamp((BytesSent * 100.0) / SizeBytes, 0.0, 100.0) : 0.0;
    public int CurrentChunk => (int)(BytesSent / (64L * 1024 * 1024)) + (BytesSent > 0 ? 1 : 0);
    public int TotalChunks => Math.Max(1, (int)Math.Ceiling(SizeBytes / (64.0 * 1024 * 1024)));
    public bool HasSrt => !string.IsNullOrWhiteSpace(CompanionSrtPath);

    public string FormattedProgress =>
        $"{ProgressPercent:0.0}% ({UnifiedFootageItem.FormatBytes(BytesSent)} / {UnifiedFootageItem.FormatBytes(SizeBytes)})";

    public string FormattedSpeed => SpeedBytesPerSec > 0.1
        ? $"{UnifiedFootageItem.FormatBytes((long)SpeedBytesPerSec)}/s"
        : "--";
}

public enum TransferStage
{
    Preparing,
    HashingLocalMd5,
    StagingToPc,
    ConnectingDrive,
    UploadingStream,
    UploadingCompanionSrt,
    VerifyingServerMd5,
    Completed
}

public readonly record struct TransferProgressSnapshot(
    TransferStage Stage,
    long BytesSent,
    long TotalBytes,
    double SpeedBytesPerSec,
    double? EtaSeconds,
    double ElapsedSeconds,
    int CurrentChunk,
    int TotalChunks,
    string DetailMessage = "");

public readonly record struct CloudIndexSyncResult(
    int IndexedClipCount,
    long QuotaUsedBytes,
    long QuotaTotalBytes,
    string RootFolderId,
    string ResolvedEmail,
    string ResolvedDisplayName,
    DateTime SyncedUtc);

public sealed record UploadExecutionInput(
    string JobId,
    string FileName,
    string SourcePath,
    string? CompanionSrtPath,
    string? StagingPath,
    bool UseStaging,
    long SizeBytes,
    string Md5Checksum,
    string TargetAccountId,
    string TargetAccountEmail,
    string TargetRootFolderId,
    string TargetRootFolderName,
    string AuthProvider,
    string SessionLabel,
    DateTime CaptureTimeLocal,
    string? ResumableSessionUri,
    bool InitialIsFavorite = false,
    IReadOnlyList<string>? InitialTags = null,
    DateTime? InitialLabelsUpdatedUtc = null);

public sealed class TelemetryFrame
{
    public int Index { get; init; }
    public TimeSpan StartTime { get; init; }
    public TimeSpan EndTime { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public double? RelativeAltitudeMeters { get; init; }
    public double? AbsoluteAltitudeMeters { get; init; }
    public double? DistanceMeters { get; init; }
    public double? SpeedMps { get; init; }
    public double? VerticalSpeedMps { get; init; }
    public int? Iso { get; init; }
    public string? Shutter { get; init; }
    public double? FNumber { get; init; }
    public double? Ev { get; init; }
    public double? FocalLengthMm { get; init; }

    public bool HasGps => Latitude.HasValue && Longitude.HasValue &&
                          !double.IsNaN(Latitude.Value) && !double.IsNaN(Longitude.Value) &&
                          Math.Abs(Latitude.Value) <= 90.0 && Math.Abs(Longitude.Value) <= 180.0 &&
                          (Math.Abs(Latitude.Value) > 0.0001 || Math.Abs(Longitude.Value) > 0.0001);
}

public readonly record struct DroneTrajectoryPoint(
    int PointIndex,
    int FrameIndex,
    TimeSpan Timestamp,
    double Latitude,
    double Longitude,
    double? RelativeAltitudeMeters,
    double HeadingDegrees,
    double CumulativeDistanceMeters);

public readonly record struct DroneMapPose(
    double Latitude,
    double Longitude,
    double HeadingDegrees,
    int ActivePointIndex,
    double? RelativeAltitudeMeters,
    double DistanceFromHomeMeters,
    double TraveledPathMeters);

public sealed class DroneTrajectorySummary
{
    public static DroneTrajectorySummary Empty { get; } = new();

    public IReadOnlyList<DroneTrajectoryPoint> Points { get; init; } = [];
    public double MinLatitude { get; init; }
    public double MaxLatitude { get; init; }
    public double MinLongitude { get; init; }
    public double MaxLongitude { get; init; }
    public double CenterLatitude { get; init; }
    public double CenterLongitude { get; init; }
    public double SpanMeters { get; init; }
    public double TotalPathLengthMeters { get; init; }

    public bool HasValidCoordinates => Points.Count > 0;
    public DroneTrajectoryPoint? HomePoint => Points.Count > 0 ? Points[0] : null;
}

public sealed class FreeUpSpaceCandidate
{
    public required UnifiedFootageItem Item { get; init; }
    public required string PrimaryPath { get; init; }
    public long PrimaryBytes { get; init; }
    public string? ProxyPath { get; init; }
    public long ProxyBytes { get; init; }
    public string? ThumbSidecarPath { get; init; }
    public long ThumbSidecarBytes { get; init; }
    public string? SrtPath { get; init; }
    public long SrtBytes { get; init; }
    public required string VerifiedCloudAccountEmail { get; init; }
    public required string VerifiedCloudFileId { get; init; }
    public required string VerifiedMd5 { get; init; }

    public long TotalBytes => PrimaryBytes + ProxyBytes + ThumbSidecarBytes + SrtBytes;
}

public sealed class FreeUpSpacePlan
{
    public string DriveRoot { get; init; } = string.Empty;
    public IReadOnlyList<FreeUpSpaceCandidate> VerifiedCandidates { get; init; } = [];
    public int LockedUnuploadedCount { get; init; }
    public long LockedUnuploadedBytes { get; init; }

    public int VideoAndPhotoCount => VerifiedCandidates.Count;
    public int ProxyCount => VerifiedCandidates.Count(c => !string.IsNullOrWhiteSpace(c.ProxyPath));
    public int SrtCount => VerifiedCandidates.Count(c => !string.IsNullOrWhiteSpace(c.SrtPath));

    public long PrimaryBytes => VerifiedCandidates.Sum(c => c.PrimaryBytes);
    public long ProxyBytes => VerifiedCandidates.Sum(c => c.ProxyBytes);
    public long SrtBytes => VerifiedCandidates.Sum(c => c.SrtBytes);
    public long TotalReclaimableBytes => VerifiedCandidates.Sum(c => c.TotalBytes);
}

public sealed class WatchedFolderRecord : ObservableObject
{
    public string FolderPath { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
    public int TotalClips { get; set; }
    public int SyncedClips { get; set; }
    public int PendingClips { get; set; }

    public string FormattedClipSummary =>
        SkyVault.Core.Localization.LocalizationService.Instance.Format(
            "WatchedFolderSummaryFormat",
            TotalClips,
            SyncedClips,
            PendingClips);

    public void NotifyLocalizationChanged()
    {
        OnPropertyChanged(nameof(FormattedClipSummary));
    }
}

public sealed class DriveExplorerItem
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public long SizeBytes { get; set; }
    public string MimeType { get; set; } = string.Empty;
    public DateTime ModifiedLocal { get; set; }
    public string Md5Checksum { get; set; } = string.Empty;
    public string? WebViewLink { get; set; }
    public DriveExplorerItem Self => this;

    public string FormattedSize => IsDirectory ? "Folder" : UnifiedFootageItem.FormatBytes(SizeBytes);
    public string FormattedDate => ModifiedLocal > new DateTime(2001, 1, 1)
        ? ModifiedLocal.ToString("dd MMM yyyy HH:mm", SkyVault.Core.Localization.LocalizationService.Instance.CurrentCulture)
        : "--";
    public string ShortMd5 => string.IsNullOrWhiteSpace(Md5Checksum)
        ? "--"
        : (Md5Checksum.Length > 12 ? $"{Md5Checksum[..12]}..." : Md5Checksum);
}

public enum CloudStreamQuality
{
    Auto = 0,
    DataSaver = 1,
    StandardBuffered = 2,
    Original = 3
}

public sealed class AppSettingsModel
{
    public string LanguageCode { get; set; } = "id-ID";
    public string ThemeMode { get; set; } = "Dark";
    public string StagingFolderPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SkyVault",
        "Staging");
    public bool AutoCleanStaging { get; set; } = true;
    public long BandwidthLimitKbps { get; set; } = 0; // 0 = Unlimited
    public bool SyncProxyFiles { get; set; } = false;
    public bool MinimizeToTray { get; set; } = true;
    /// <summary>
    /// Always enforced (mandatory) to prevent data loss when a cloud copy was deleted or trashed externally.
    /// </summary>
    public bool VerifyLiveBeforeDelete { get => true; set { } }
    public string DefaultSessionLabel { get; set; } = string.Empty;
    public CloudStreamQuality CloudStreamQuality { get; set; } = CloudStreamQuality.Auto;
    public bool AutoCheckUpdates { get; set; } = true;
    public string LastSeenAppVersion { get; set; } = string.Empty;
    public int UiScalePercent { get; set; } = Services.UiScalingPolicy.DefaultUiScalePercent;
    public int TextScalePercent { get; set; } = Services.UiScalingPolicy.DefaultTextScalePercent;
}

public enum TimelineRailMarkerKind
{
    PrimaryLabel,
    Dot
}

public readonly record struct TimelineGroupSpan(
    int GroupIndex,
    DateOnly Date,
    int ItemCount,
    double TopPx,
    double HeightPx,
    double NormalizedStart,
    double NormalizedEnd)
{
    public double BottomPx => TopPx + HeightPx;
}

public readonly record struct TimelineRailMarker(
    TimelineRailMarkerKind Kind,
    string Label,
    DateOnly Date,
    int TargetGroupIndex,
    double NormalizedPosition,
    double PixelY);

public readonly record struct TimelineScrubTarget(
    int GroupIndex,
    DateOnly Date,
    double NormalizedRatio,
    double DocumentOffsetPx,
    double IntraGroupOffsetPx,
    double IntraGroupFraction);

public sealed class TimelineScrubberLayout
{
    public static TimelineScrubberLayout Empty { get; } = new();

    public IReadOnlyList<TimelineGroupSpan> GroupSpans { get; init; } = [];
    public IReadOnlyList<TimelineRailMarker> Markers { get; init; } = [];
    public double TotalExtentPx { get; init; }
    public double TrackHeightPx { get; init; }
    public int Columns { get; init; }
    public int DistinctYearCount { get; init; }
    public int DistinctMonthCount { get; init; }

    public bool HasGroups => GroupSpans.Count > 0;
}
