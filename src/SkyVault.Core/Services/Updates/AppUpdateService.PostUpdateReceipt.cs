using System.Text;
using System.Text.Json;
using SkyVault.Core.Localization;

namespace SkyVault.Core.Services;

public sealed partial class AppUpdateService
{
    public void SavePendingUpdateReceipt(AppUpdateCheckResult release)
    {
        try
        {
            Directory.CreateDirectory(_appStateDir);
            var receipt = new PendingUpdateReceipt(
                PreviousVersion: release.CurrentVersion,
                TargetVersion: release.LatestVersion,
                ReleaseTitle: string.IsNullOrWhiteSpace(release.ReleaseTitle)
                    ? $"SkyVault v{release.LatestVersion}"
                    : release.ReleaseTitle,
                ReleaseNotes: release.ReleaseNotes ?? string.Empty,
                HtmlReleaseUrl: release.HtmlReleaseUrl,
                PublishedAtUtc: release.PublishedAtUtc,
                SavedAtUtc: DateTime.UtcNow);

            string json = JsonSerializer.Serialize(receipt, JsonOptions);
            File.WriteAllText(PendingUpdateReceiptPath, json, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.LogWarning("AutoUpdate", $"Gagal menyimpan penanda pasca-pembaruan: {ex.Message}");
        }
    }

    public PendingUpdateReceipt? TryReadPendingUpdateReceipt()
    {
        try
        {
            if (!File.Exists(PendingUpdateReceiptPath))
            {
                return null;
            }

            string json = File.ReadAllText(PendingUpdateReceiptPath, Encoding.UTF8);
            return JsonSerializer.Deserialize<PendingUpdateReceipt>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public void ClearPendingUpdateReceipt()
    {
        try
        {
            if (File.Exists(PendingUpdateReceiptPath))
            {
                File.Delete(PendingUpdateReceiptPath);
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// Detects whether SkyVault just started after a successful update (via in-app updater receipt,
    /// --post-update flag, or a version bump relative to LastSeenAppVersion) and returns the changelog
    /// payload to display in the bottom-right post-update card.
    /// </summary>
    public async Task<PostUpdateChangelogNotification?> TryResolvePostUpdateNotificationAsync(
        string? lastSeenAppVersion,
        bool launchedFromPostUpdateFlag,
        Version? currentVersionOverride = null,
        bool allowRemoteFetch = true,
        CancellationToken ct = default)
    {
        Version currentVer = currentVersionOverride ?? GetCurrentVersion();
        string currentStr = $"{currentVer.Major}.{currentVer.Minor}.{currentVer.Build}";

        var receipt = TryReadPendingUpdateReceipt();
        if (receipt is not null)
        {
            bool targetReached = TryParseSemanticVersion(receipt.TargetVersion, out Version targetVer) && currentVer >= targetVer;
            bool prevExceeded = TryParseSemanticVersion(receipt.PreviousVersion, out Version prevVer) && currentVer > prevVer;

            if (targetReached || prevExceeded || launchedFromPostUpdateFlag)
            {
                ClearPendingUpdateReceipt();

                string notes = receipt.ReleaseNotes?.Trim() ?? string.Empty;
                string title = string.IsNullOrWhiteSpace(receipt.ReleaseTitle) ? $"SkyVault v{currentStr}" : receipt.ReleaseTitle;
                string? htmlUrl = receipt.HtmlReleaseUrl;
                DateTime? pubUtc = receipt.PublishedAtUtc;

                if (string.IsNullOrWhiteSpace(notes))
                {
                    var resolved = await ResolveChangelogForVersionAsync(currentVer, allowRemoteFetch, ct).ConfigureAwait(false);
                    if (resolved is not null)
                    {
                        notes = resolved.BodyMarkdown;
                        title = resolved.Title;
                        htmlUrl ??= resolved.HtmlReleaseUrl;
                        pubUtc ??= resolved.PublishedAtUtc;
                    }
                }

                if (string.IsNullOrWhiteSpace(notes))
                {
                    notes = LocalizationService.Instance["UpdateDlgDefaultNotes"];
                }

                return new PostUpdateChangelogNotification(
                    PreviousVersion: receipt.PreviousVersion,
                    CurrentVersion: currentStr,
                    Title: title,
                    ReleaseNotesMarkdown: notes,
                    HtmlReleaseUrl: htmlUrl,
                    PublishedAtUtc: pubUtc);
            }

            // Stale receipt older than 7 days where update was never completed
            if (DateTime.UtcNow - receipt.SavedAtUtc > TimeSpan.FromDays(7))
            {
                ClearPendingUpdateReceipt();
            }
        }

        bool versionUpgraded = TryParseSemanticVersion(lastSeenAppVersion, out Version lastSeenVer) && currentVer > lastSeenVer;
        if (!versionUpgraded && !launchedFromPostUpdateFlag)
        {
            return null;
        }

        var entry = await ResolveChangelogForVersionAsync(currentVer, allowRemoteFetch, ct).ConfigureAwait(false);
        string fallbackNotes = entry is { BodyMarkdown.Length: > 0 }
            ? entry.BodyMarkdown
            : LocalizationService.Instance["UpdateDlgDefaultNotes"];

        return new PostUpdateChangelogNotification(
            PreviousVersion: string.IsNullOrWhiteSpace(lastSeenAppVersion) ? currentStr : lastSeenAppVersion!,
            CurrentVersion: currentStr,
            Title: entry?.Title ?? $"SkyVault v{currentStr}",
            ReleaseNotesMarkdown: fallbackNotes,
            HtmlReleaseUrl: entry?.HtmlReleaseUrl ?? $"https://github.com/{_repoOwner}/{_repoName}/releases/tag/v{currentStr}",
            PublishedAtUtc: entry?.PublishedAtUtc);
    }

    private async Task<AppReleaseChangelogEntry?> ResolveChangelogForVersionAsync(
        Version targetVer,
        bool allowRemoteFetch,
        CancellationToken ct)
    {
        string targetStr = $"{targetVer.Major}.{targetVer.Minor}.{targetVer.Build}";
        var localList = GetCachedOrEmbeddedChangelogs(targetVer);
        var exactLocal = localList.FirstOrDefault(e => string.Equals(e.Version, targetStr, StringComparison.OrdinalIgnoreCase));
        if (exactLocal is { BodyMarkdown.Length: > 0 })
        {
            return exactLocal;
        }

        if (allowRemoteFetch)
        {
            var fetched = await FetchReleaseChangelogsAsync(forceRefresh: false, maxCount: 20, currentVersionOverride: targetVer, ct: ct).ConfigureAwait(false);
            var exactRemote = fetched.FirstOrDefault(e => string.Equals(e.Version, targetStr, StringComparison.OrdinalIgnoreCase));
            if (exactRemote is not null)
            {
                return exactRemote;
            }

            if (fetched.Count > 0)
            {
                return fetched[0];
            }
        }

        return localList.FirstOrDefault();
    }
}
