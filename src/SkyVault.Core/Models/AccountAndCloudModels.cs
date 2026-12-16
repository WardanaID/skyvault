using CommunityToolkit.Mvvm.ComponentModel;

namespace SkyVault.Core.Models;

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
