namespace SkyVault.Core.Services;

public sealed record AppUpdateCheckResult(
    bool IsUpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseTitle,
    string ReleaseNotes,
    string HtmlReleaseUrl,
    string? InstallerDownloadUrl,
    string? InstallerFileName,
    long InstallerSizeBytes,
    string? PortableDownloadUrl,
    string? ChecksumsDownloadUrl,
    DateTime? PublishedAtUtc,
    string StatusMessage);

public sealed record AppReleaseChangelogEntry(
    string Version,
    string Title,
    string BodyMarkdown,
    DateTime? PublishedAtUtc,
    string? HtmlReleaseUrl,
    bool IsCurrentVersion = false);

public sealed record PendingUpdateReceipt(
    string PreviousVersion,
    string TargetVersion,
    string ReleaseTitle,
    string ReleaseNotes,
    string? HtmlReleaseUrl,
    DateTime? PublishedAtUtc,
    DateTime SavedAtUtc);

public sealed record PostUpdateChangelogNotification(
    string PreviousVersion,
    string CurrentVersion,
    string Title,
    string ReleaseNotesMarkdown,
    string? HtmlReleaseUrl,
    DateTime? PublishedAtUtc);

public sealed record VisibleUpdaterLaunchOptions(
    string InstallerExePath,
    int CurrentProcessId,
    string CurrentVersion,
    string TargetVersion,
    string? CustomAppDirectory = null,
    bool IsDarkTheme = true,
    double? WindowLeft = null,
    double? WindowTop = null);

public sealed record UpdateDownloadProgress(
    long BytesDownloaded,
    long TotalBytes,
    double SpeedBytesPerSec,
    string StageText)
{
    public double Percent => TotalBytes > 0
        ? Math.Clamp((BytesDownloaded * 100.0) / TotalBytes, 0.0, 100.0)
        : 0.0;
}
