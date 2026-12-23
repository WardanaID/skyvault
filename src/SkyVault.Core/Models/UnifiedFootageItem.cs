using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SkyVault.Core.Models;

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
    public string? LocalVolumeId { get; set; }
    public string? LocalRelativePath { get; set; }
    public long LocalLastWriteUtcTicks { get; set; }
    public string? CompanionThumbPath { get; set; }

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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResolutionBadge))]
    private int _width;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResolutionBadge))]
    private int _height;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormattedDuration))]
    private long _durationMs;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResolutionBadge))]
    private double _frameRate;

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
