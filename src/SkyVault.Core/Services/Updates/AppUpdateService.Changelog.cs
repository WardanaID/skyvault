using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SkyVault.Core.Localization;

namespace SkyVault.Core.Services;

public sealed partial class AppUpdateService
{
    private static readonly Regex ChangelogHeadingRegex = new(
        @"^##\s+\[?v?(?<ver>\d+\.\d+(?:\.\d+)?)\]?(?:\s*[-–—]\s*(?<date>\d{4}-\d{2}-\d{2}))?(?:\s*[-–—:]\s*(?<title>.+))?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static IReadOnlyList<AppReleaseChangelogEntry> ParseEmbeddedChangelogMarkdown(
        string markdown,
        Version? currentVersionOverride = null)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return [];
        }

        Version currentVer = currentVersionOverride ?? GetCurrentVersion();
        var entries = new List<AppReleaseChangelogEntry>();
        string? activeVersion = null;
        string? activeTitle = null;
        DateTime? activeDateUtc = null;
        var bodyLines = new List<string>();

        void FlushCurrent()
        {
            if (string.IsNullOrWhiteSpace(activeVersion))
            {
                return;
            }

            string body = string.Join('\n', bodyLines).Trim();
            TryParseSemanticVersion(activeVersion, out Version parsedVer);
            string normalizedVer = $"{parsedVer.Major}.{parsedVer.Minor}.{parsedVer.Build}";
            string resolvedTitle = string.IsNullOrWhiteSpace(activeTitle)
                ? $"SkyVault v{normalizedVer}"
                : activeTitle!;

            entries.Add(new AppReleaseChangelogEntry(
                Version: normalizedVer,
                Title: resolvedTitle,
                BodyMarkdown: body,
                PublishedAtUtc: activeDateUtc,
                HtmlReleaseUrl: $"https://github.com/{DefaultRepoOwner}/{DefaultRepoName}/releases/tag/v{normalizedVer}",
                IsCurrentVersion: parsedVer == currentVer));
        }

        string normalizedText = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        foreach (string line in normalizedText.Split('\n'))
        {
            var match = ChangelogHeadingRegex.Match(line.Trim());
            if (match.Success && TryParseSemanticVersion(match.Groups["ver"].Value, out Version headingVer))
            {
                FlushCurrent();
                bodyLines.Clear();
                activeVersion = $"{headingVer.Major}.{headingVer.Minor}.{headingVer.Build}";
                string rawTitle = match.Groups["title"].Value.Trim();
                activeTitle = string.IsNullOrWhiteSpace(rawTitle) ? $"SkyVault v{activeVersion}" : rawTitle;
                activeDateUtc = DateTime.TryParseExact(
                    match.Groups["date"].Value.Trim(),
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out DateTime dt)
                    ? dt
                    : null;
            }
            else if (activeVersion is not null)
            {
                bodyLines.Add(line);
            }
        }

        FlushCurrent();
        return SortChangelogsDescending(entries);
    }

    public static IReadOnlyList<AppReleaseChangelogEntry> GetEmbeddedChangelogs(Version? currentVersionOverride = null)
    {
        try
        {
            using Stream? stream = typeof(AppUpdateService).Assembly.GetManifestResourceStream(EmbeddedChangelogResourceName);
            if (stream is null)
            {
                return [];
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            return ParseEmbeddedChangelogMarkdown(reader.ReadToEnd(), currentVersionOverride);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.LogWarning("Changelog", $"Gagal membaca CHANGELOG.md tertanam: {ex.Message}");
            return [];
        }
    }

    public static IReadOnlyList<AppReleaseChangelogEntry> ParseGitHubReleasesJson(
        string json,
        Version? currentVersionOverride = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        Version currentVer = currentVersionOverride ?? GetCurrentVersion();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var entries = new List<AppReleaseChangelogEntry>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            string tagName = item.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
            if (!TryParseSemanticVersion(tagName, out Version parsedVer))
            {
                continue;
            }

            string versionStr = $"{parsedVer.Major}.{parsedVer.Minor}.{parsedVer.Build}";
            string title = item.TryGetProperty("name", out var nameEl) && !string.IsNullOrWhiteSpace(nameEl.GetString())
                ? nameEl.GetString()!.Trim()
                : $"SkyVault v{versionStr}";
            string body = item.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? string.Empty).Trim() : string.Empty;
            string? htmlUrl = item.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() : null;
            DateTime? publishedUtc = item.TryGetProperty("published_at", out var pubEl) &&
                                     DateTimeOffset.TryParse(pubEl.GetString(), out var dto)
                ? dto.UtcDateTime
                : null;

            entries.Add(new AppReleaseChangelogEntry(
                Version: versionStr,
                Title: title,
                BodyMarkdown: body,
                PublishedAtUtc: publishedUtc,
                HtmlReleaseUrl: htmlUrl,
                IsCurrentVersion: parsedVer == currentVer));
        }

        return SortChangelogsDescending(entries);
    }

    public static IReadOnlyList<AppReleaseChangelogEntry> MergeChangelogs(
        IEnumerable<AppReleaseChangelogEntry> primary,
        IEnumerable<AppReleaseChangelogEntry> fallback,
        Version? currentVersionOverride = null)
    {
        Version currentVer = currentVersionOverride ?? GetCurrentVersion();
        var byVersion = new Dictionary<string, AppReleaseChangelogEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in fallback)
        {
            if (!TryParseSemanticVersion(entry.Version, out Version v)) continue;
            string key = $"{v.Major}.{v.Minor}.{v.Build}";
            byVersion[key] = entry with { Version = key, IsCurrentVersion = v == currentVer };
        }

        foreach (var entry in primary)
        {
            if (!TryParseSemanticVersion(entry.Version, out Version v)) continue;
            string key = $"{v.Major}.{v.Minor}.{v.Build}";

            if (byVersion.TryGetValue(key, out var existing))
            {
                string mergedBody = !string.IsNullOrWhiteSpace(entry.BodyMarkdown)
                    ? entry.BodyMarkdown
                    : existing.BodyMarkdown;
                string mergedTitle = !string.IsNullOrWhiteSpace(entry.Title)
                    ? entry.Title
                    : existing.Title;
                DateTime? mergedDate = entry.PublishedAtUtc ?? existing.PublishedAtUtc;
                string? mergedUrl = !string.IsNullOrWhiteSpace(entry.HtmlReleaseUrl)
                    ? entry.HtmlReleaseUrl
                    : existing.HtmlReleaseUrl;

                byVersion[key] = new AppReleaseChangelogEntry(
                    key,
                    mergedTitle,
                    mergedBody,
                    mergedDate,
                    mergedUrl,
                    v == currentVer);
            }
            else
            {
                byVersion[key] = entry with { Version = key, IsCurrentVersion = v == currentVer };
            }
        }

        return SortChangelogsDescending(byVersion.Values);
    }

    public static string BuildFullChangelogMarkdown(IReadOnlyList<AppReleaseChangelogEntry> entries)
    {
        if (entries.Count == 0)
        {
            return LocalizationService.Instance["UpdateDlgDefaultNotes"];
        }

        var loc = LocalizationService.Instance;
        var sb = new StringBuilder();
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (i > 0)
            {
                sb.AppendLine();
                sb.AppendLine("---");
                sb.AppendLine();
            }

            string dateSuffix = e.PublishedAtUtc.HasValue
                ? $" — {e.PublishedAtUtc.Value.ToLocalTime().ToString("dd MMM yyyy", loc.CurrentCulture)}"
                : string.Empty;
            string currentSuffix = e.IsCurrentVersion
                ? $" ({loc["ChangelogInstalledBadge"]})"
                : string.Empty;

            sb.AppendLine($"## {e.Title}{currentSuffix}{dateSuffix}");
            sb.AppendLine();
            sb.AppendLine(string.IsNullOrWhiteSpace(e.BodyMarkdown)
                ? loc["UpdateDlgDefaultNotes"]
                : e.BodyMarkdown.Trim());
        }

        return sb.ToString().Trim();
    }

    public IReadOnlyList<AppReleaseChangelogEntry> GetCachedOrEmbeddedChangelogs(Version? currentVersionOverride = null)
    {
        Version currentVer = currentVersionOverride ?? GetCurrentVersion();
        var embedded = GetEmbeddedChangelogs(currentVer);
        var diskCached = TryReadDiskChangelogCache();
        var baseList = diskCached.Count > 0
            ? MergeChangelogs(diskCached, embedded, currentVer)
            : embedded;

        if (_memoryChangelogCache is { Count: > 0 })
        {
            return MergeChangelogs(_memoryChangelogCache, baseList, currentVer);
        }

        return baseList;
    }

    public async Task<IReadOnlyList<AppReleaseChangelogEntry>> FetchReleaseChangelogsAsync(
        bool forceRefresh = false,
        int maxCount = 30,
        Version? currentVersionOverride = null,
        CancellationToken ct = default)
    {
        Version currentVer = currentVersionOverride ?? GetCurrentVersion();

        if (!forceRefresh &&
            _memoryChangelogCache is { Count: > 0 } &&
            DateTime.UtcNow - _memoryChangelogCachedAtUtc < TimeSpan.FromMinutes(10))
        {
            return _memoryChangelogCache;
        }

        var fallback = GetCachedOrEmbeddedChangelogs(currentVer);
        string currentStr = $"{currentVer.Major}.{currentVer.Minor}.{currentVer.Build}";
        string apiUrl = $"https://api.github.com/repos/{_repoOwner}/{_repoName}/releases?per_page={Math.Clamp(maxCount, 1, 50)}";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", $"SkyVault-Desktop/{currentStr}");
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var remoteEntries = ParseGitHubReleasesJson(json, currentVer);
                if (remoteEntries.Count > 0)
                {
                    var merged = MergeChangelogs(remoteEntries, fallback, currentVer);
                    _memoryChangelogCache = merged;
                    _memoryChangelogCachedAtUtc = DateTime.UtcNow;
                    TryWriteDiskChangelogCache(merged);
                    return merged;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.LogWarning("Changelog", $"Tidak dapat mengambil daftar changelog dari GitHub Releases (menggunakan cache lokal): {ex.Message}");
        }

        _memoryChangelogCache = fallback;
        _memoryChangelogCachedAtUtc = DateTime.UtcNow;
        return fallback;
    }

    private IReadOnlyList<AppReleaseChangelogEntry> TryReadDiskChangelogCache()
    {
        try
        {
            if (!File.Exists(ChangelogCachePath))
            {
                return [];
            }

            string json = File.ReadAllText(ChangelogCachePath, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<AppReleaseChangelogEntry>>(json, JsonOptions);
            return list is { Count: > 0 } ? SortChangelogsDescending(list) : [];
        }
        catch
        {
            return [];
        }
    }

    private void TryWriteDiskChangelogCache(IReadOnlyList<AppReleaseChangelogEntry> entries)
    {
        try
        {
            Directory.CreateDirectory(_appStateDir);
            string json = JsonSerializer.Serialize(entries, JsonOptions);
            File.WriteAllText(ChangelogCachePath, json, Encoding.UTF8);
        }
        catch
        {
        }
    }

    private static IReadOnlyList<AppReleaseChangelogEntry> SortChangelogsDescending(IEnumerable<AppReleaseChangelogEntry> entries)
    {
        return entries
            .OrderByDescending(e => TryParseSemanticVersion(e.Version, out var v) ? v : new Version(0, 0, 0))
            .ToList();
    }
}
