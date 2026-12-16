using CommunityToolkit.Mvvm.ComponentModel;

namespace SkyVault.Core.Models;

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
