using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;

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

/// <summary>
/// Self-contained GitHub Releases auto-updater & changelog manager for SkyVault.
/// - Queries public GitHub Releases API (WardanaID/skyvault) without requiring user tokens.
/// - Streams installer download with live throughput telemetry.
/// - Strictly enforces HTTPS + Windows PE MZ signature + cryptographic SHA-256 integrity against SHA256SUMS.txt (fail-closed).
/// - Launches a visible branded progress window to apply Inno Setup updates and relaunch SkyVault.
/// - Tracks post-update receipts & merged local/remote release changelogs.
/// </summary>
public sealed class AppUpdateService
{
    public const string DefaultRepoOwner = "WardanaID";
    public const string DefaultRepoName = "skyvault";
    private const string EmbeddedChangelogResourceName = "SkyVault.Core.CHANGELOG.md";

    private static readonly Regex ChangelogHeadingRegex = new(
        @"^##\s+\[?v?(?<ver>\d+\.\d+(?:\.\d+)?)\]?(?:\s*[-–—]\s*(?<date>\d{4}-\d{2}-\d{2}))?(?:\s*[-–—:]\s*(?<title>.+))?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly HttpClient UpdateHttp = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(12)
    })
    {
        Timeout = TimeSpan.FromMinutes(15)
    };

    private readonly string _repoOwner;
    private readonly string _repoName;
    private readonly string _updatesStagingDir;
    private readonly string _appStateDir;
    private readonly HttpClient _httpClient;
    private IReadOnlyList<AppReleaseChangelogEntry>? _memoryChangelogCache;
    private DateTime _memoryChangelogCachedAtUtc = DateTime.MinValue;

    public AppUpdateService(
        string repoOwner = DefaultRepoOwner,
        string repoName = DefaultRepoName,
        string? customStateDir = null,
        string? customUpdatesStagingDir = null,
        HttpMessageHandler? httpMessageHandler = null)
    {
        _repoOwner = repoOwner;
        _repoName = repoName;
        _updatesStagingDir = customUpdatesStagingDir ?? Path.Combine(Path.GetTempPath(), "SkyVaultUpdates");
        _appStateDir = customStateDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkyVault");
        _httpClient = httpMessageHandler is not null
            ? new HttpClient(httpMessageHandler) { Timeout = TimeSpan.FromMinutes(15) }
            : UpdateHttp;
    }

    private string PendingUpdateReceiptPath => Path.Combine(_appStateDir, "pending_update.json");
    private string ChangelogCachePath => Path.Combine(_appStateDir, "changelog_cache.json");

    public static Version GetCurrentVersion()
    {
        var v = Assembly.GetEntryAssembly()?.GetName().Version
                ?? typeof(AppUpdateService).Assembly.GetName().Version
                ?? new Version(1, 0, 0);
        return new Version(
            Math.Max(0, v.Major),
            Math.Max(0, v.Minor),
            Math.Max(0, v.Build));
    }

    public static string GetCurrentVersionString()
    {
        var v = GetCurrentVersion();
        return $"{v.Major}.{v.Minor}.{v.Build}";
    }

    public static bool TryParseSemanticVersion(string? rawTagOrVersion, out Version parsed)
    {
        parsed = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(rawTagOrVersion)) return false;

        string cleaned = rawTagOrVersion.Trim();
        if (cleaned.StartsWith('v') || cleaned.StartsWith('V'))
        {
            cleaned = cleaned[1..];
        }

        int dashIdx = cleaned.IndexOf('-');
        if (dashIdx > 0)
        {
            cleaned = cleaned[..dashIdx];
        }

        int plusIdx = cleaned.IndexOf('+');
        if (plusIdx > 0)
        {
            cleaned = cleaned[..plusIdx];
        }

        var parts = cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts.Length > 4) return false;

        if (!int.TryParse(parts[0], out int major) || !int.TryParse(parts[1], out int minor))
        {
            return false;
        }

        int build = parts.Length >= 3 && int.TryParse(parts[2], out int b) ? b : 0;
        parsed = new Version(Math.Max(0, major), Math.Max(0, minor), Math.Max(0, build));
        return true;
    }

    public static string? ParseExpectedSha256ForAsset(string checksumsText, string assetFileName)
    {
        if (string.IsNullOrWhiteSpace(checksumsText) || string.IsNullOrWhiteSpace(assetFileName))
        {
            return null;
        }

        foreach (string rawLine in checksumsText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length < 66) continue;

            // Format: "<64-hex-sha256>  SkyVault-Setup-win-x64.exe" or "<64-hex-sha256> *SkyVault-Setup-win-x64.exe"
            int spaceIdx = line.IndexOfAny([' ', '\t']);
            if (spaceIdx != 64) continue;

            string candidateHash = line[..64];
            string candidateName = Path.GetFileName(line[spaceIdx..].Trim().TrimStart('*'));
            if (string.Equals(candidateName, assetFileName, StringComparison.OrdinalIgnoreCase) &&
                candidateHash.All(Uri.IsHexDigit))
            {
                return candidateHash.ToLowerInvariant();
            }
        }

        return null;
    }

    public async Task<AppUpdateCheckResult> CheckForUpdatesAsync(
        Version? currentVersionOverride = null,
        CancellationToken ct = default)
    {
        Version currentVer = currentVersionOverride ?? GetCurrentVersion();
        string currentStr = $"{currentVer.Major}.{currentVer.Minor}.{currentVer.Build}";
        string apiUrl = $"https://api.github.com/repos/{_repoOwner}/{_repoName}/releases/latest";
        string webReleasesUrl = $"https://github.com/{_repoOwner}/{_repoName}/releases";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", $"SkyVault-Desktop/{currentStr}");
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return new AppUpdateCheckResult(
                    false,
                    currentStr,
                    currentStr,
                    string.Empty,
                    string.Empty,
                    webReleasesUrl,
                    null,
                    null,
                    0,
                    null,
                    null,
                    null,
                    LocalizationService.Instance.Format("UpdateNoPublicReleaseFormat", currentStr));
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new AppUpdateCheckResult(
                    false,
                    currentStr,
                    currentStr,
                    string.Empty,
                    string.Empty,
                    webReleasesUrl,
                    null,
                    null,
                    0,
                    null,
                    null,
                    null,
                    LocalizationService.Instance.Format("UpdateCheckHttpErrorFormat", (int)resp.StatusCode));
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseGitHubLatestReleaseJson(json, currentVer);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.LogWarning("AutoUpdate", $"Gagal memeriksa pembaruan aplikasi: {ex.Message}");
            return new AppUpdateCheckResult(
                false,
                currentStr,
                currentStr,
                string.Empty,
                string.Empty,
                webReleasesUrl,
                null,
                null,
                0,
                null,
                null,
                null,
                LocalizationService.Instance.Format("UpdateCheckNetworkErrorFormat", ex.Message));
        }
    }

    public static AppUpdateCheckResult ParseGitHubLatestReleaseJson(string json, Version currentVer)
    {
        string currentStr = $"{currentVer.Major}.{currentVer.Minor}.{currentVer.Build}";
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string tagName = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
        string title = root.TryGetProperty("name", out var nameEl) && !string.IsNullOrWhiteSpace(nameEl.GetString())
            ? nameEl.GetString()!
            : tagName;
        string body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? "" : "";
        string htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? "" : "";
        DateTime? publishedUtc = root.TryGetProperty("published_at", out var pubEl) && DateTimeOffset.TryParse(pubEl.GetString(), out var dto)
            ? dto.UtcDateTime
            : null;

        string? installerUrl = null;
        string? installerName = null;
        long installerSize = 0;
        string? portableUrl = null;
        string? checksumsUrl = null;

        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                string aName = asset.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                string dlUrl = asset.TryGetProperty("browser_download_url", out var bdu) ? bdu.GetString() ?? "" : "";
                long aSize = asset.TryGetProperty("size", out var szEl) && szEl.TryGetInt64(out var sv) ? sv : 0;

                if (string.IsNullOrWhiteSpace(aName) || string.IsNullOrWhiteSpace(dlUrl)) continue;

                if (aName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    (installerUrl is null || aName.Contains("Setup", StringComparison.OrdinalIgnoreCase)))
                {
                    installerUrl = dlUrl;
                    installerName = aName;
                    installerSize = aSize;
                }
                else if (aName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && portableUrl is null)
                {
                    portableUrl = dlUrl;
                }
                else if (aName.Contains("SHA256", StringComparison.OrdinalIgnoreCase))
                {
                    checksumsUrl = dlUrl;
                }
            }
        }

        if (!TryParseSemanticVersion(tagName, out Version latestVer))
        {
            return new AppUpdateCheckResult(
                false,
                currentStr,
                currentStr,
                title,
                body,
                htmlUrl,
                installerUrl,
                installerName,
                installerSize,
                portableUrl,
                checksumsUrl,
                publishedUtc,
                LocalizationService.Instance.Format("UpdateAlreadyLatestFormat", currentStr));
        }

        string latestStr = $"{latestVer.Major}.{latestVer.Minor}.{latestVer.Build}";
        bool hasNewer = latestVer > currentVer;

        string status = hasNewer
            ? LocalizationService.Instance.Format("UpdateNewerAvailableFormat", latestStr, currentStr)
            : LocalizationService.Instance.Format("UpdateAlreadyLatestFormat", currentStr);

        return new AppUpdateCheckResult(
            hasNewer,
            currentStr,
            latestStr,
            title,
            body,
            htmlUrl,
            installerUrl,
            installerName,
            installerSize,
            portableUrl,
            checksumsUrl,
            publishedUtc,
            status);
    }

    public async Task<string> DownloadAndVerifyInstallerAsync(
        AppUpdateCheckResult release,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(release);

        if (string.IsNullOrWhiteSpace(release.InstallerDownloadUrl))
        {
            throw new InvalidOperationException(LocalizationService.Instance["UpdateInstallerMissing"]);
        }

        // STRICT FAIL-CLOSED POLICY: SHA256SUMS.txt manifest & installer filename are mandatory!
        if (string.IsNullOrWhiteSpace(release.ChecksumsDownloadUrl) || string.IsNullOrWhiteSpace(release.InstallerFileName))
        {
            throw new InvalidDataException(LocalizationService.Instance["UpdateChecksumManifestMissing"]);
        }

        if (!IsSecureHttpsUrl(release.InstallerDownloadUrl) || !IsSecureHttpsUrl(release.ChecksumsDownloadUrl))
        {
            throw new InvalidDataException(LocalizationService.Instance["UpdateInsecureUrlError"]);
        }

        Directory.CreateDirectory(_updatesStagingDir);
        string fileName = release.InstallerFileName!;
        string targetPath = Path.Combine(_updatesStagingDir, $"v{release.LatestVersion}_{fileName}");
        string partPath = $"{targetPath}.part";

        try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }

        progress?.Report(new UpdateDownloadProgress(0, release.InstallerSizeBytes, 0, LocalizationService.Instance["UpdateConnectingDownload"]));

        try
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get, release.InstallerDownloadUrl))
            {
                req.Headers.TryAddWithoutValidation("User-Agent", $"SkyVault-Desktop/{release.CurrentVersion}");
                using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                long totalBytes = resp.Content.Headers.ContentLength ?? release.InstallerSizeBytes;
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var outStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);

                byte[] buffer = new byte[65536];
                long downloaded = 0;
                long swStart = Stopwatch.GetTimestamp();
                long lastReportTick = 0;

                while (true)
                {
                    int read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read <= 0) break;

                    await outStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    downloaded += read;

                    long nowMs = Environment.TickCount64;
                    if (nowMs - lastReportTick >= 90 || downloaded == totalBytes)
                    {
                        lastReportTick = nowMs;
                        double elapsedSec = Math.Max(0.05, (Stopwatch.GetTimestamp() - swStart) / (double)Stopwatch.Frequency);
                        double speed = downloaded / elapsedSec;
                        progress?.Report(new UpdateDownloadProgress(
                            downloaded,
                            totalBytes,
                            speed,
                            LocalizationService.Instance.Format(
                                "UpdateDownloadingProgressFormat",
                                release.LatestVersion,
                                UnifiedFootageItem.FormatBytes(downloaded),
                                UnifiedFootageItem.FormatBytes(totalBytes))));
                    }
                }
            }

            // 1. Verify valid Windows PE MZ header
            byte[] mz = new byte[2];
            await using (var checkFs = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                int n = await checkFs.ReadAsync(mz, ct).ConfigureAwait(false);
                if (n < 2 || mz[0] != (byte)'M' || mz[1] != (byte)'Z')
                {
                    throw new InvalidDataException(LocalizationService.Instance["UpdateInvalidPeError"]);
                }
            }

            // 2. STRICT cryptographic SHA-256 verification against SHA256SUMS.txt (fail-closed)
            progress?.Report(new UpdateDownloadProgress(
                release.InstallerSizeBytes,
                release.InstallerSizeBytes,
                0,
                LocalizationService.Instance["UpdateVerifyingSha256"]));

            string sumText;
            using (var sumReq = new HttpRequestMessage(HttpMethod.Get, release.ChecksumsDownloadUrl))
            {
                sumReq.Headers.TryAddWithoutValidation("User-Agent", $"SkyVault-Desktop/{release.CurrentVersion}");
                using var sumResp = await _httpClient.SendAsync(sumReq, ct).ConfigureAwait(false);
                if (!sumResp.IsSuccessStatusCode)
                {
                    throw new InvalidDataException(
                        LocalizationService.Instance.Format("UpdateChecksumDownloadFailedFormat", (int)sumResp.StatusCode));
                }

                sumText = await sumResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }

            string? expectedSha = ParseExpectedSha256ForAsset(sumText, fileName);
            if (string.IsNullOrWhiteSpace(expectedSha))
            {
                throw new InvalidDataException(
                    LocalizationService.Instance.Format("UpdateChecksumEntryMissingFormat", fileName));
            }

            byte[] actualHashBytes;
            await using (var hashFs = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                actualHashBytes = await SHA256.HashDataAsync(hashFs, ct).ConfigureAwait(false);
            }

            byte[] expectedHashBytes = Convert.FromHexString(expectedSha);
            string actualSha = Convert.ToHexStringLower(actualHashBytes);

            if (!CryptographicOperations.FixedTimeEquals(actualHashBytes, expectedHashBytes))
            {
                throw new InvalidDataException(
                    LocalizationService.Instance.Format("UpdateSha256MismatchFormat", expectedSha[..12], actualSha[..12]));
            }

            File.Move(partPath, targetPath, overwrite: true);
            progress?.Report(new UpdateDownloadProgress(
                release.InstallerSizeBytes,
                release.InstallerSizeBytes,
                0,
                LocalizationService.Instance["UpdateIntegrityVerified"]));

            AppDiagnosticsLogger.LogInfo("AutoUpdate", $"Berhasil mengunduh & memverifikasi ketat SHA-256 installer pembaruan v{release.LatestVersion}", fileName);
            return targetPath;
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            throw;
        }
    }

    private static bool IsSecureHttpsUrl(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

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

    /// <summary>
    /// Prepares the self-cleaning PowerShell WPF Updater Progress Window script and JSON configuration.
    /// </summary>
    public (string ScriptPath, string ConfigPath, string ReadySignalPath) PrepareVisibleUpdaterFiles(VisibleUpdaterLaunchOptions options)
    {
        string targetDir = (options.CustomAppDirectory ?? AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        bool needsElevation =
            (!string.IsNullOrWhiteSpace(programFiles) && targetDir.StartsWith(programFiles, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(programFilesX86) && targetDir.StartsWith(programFilesX86, StringComparison.OrdinalIgnoreCase));

        Directory.CreateDirectory(_updatesStagingDir);
        string runId = Guid.NewGuid().ToString("N");
        string scriptPath = Path.Combine(_updatesStagingDir, $"apply_skyvault_update_{runId}.ps1");
        string configPath = Path.Combine(_updatesStagingDir, $"updater_config_{runId}.json");
        string readySignalPath = Path.Combine(_updatesStagingDir, $"updater_ready_{runId}.flag");
        string installLogPath = Path.Combine(_updatesStagingDir, $"inno_install_{runId}.log");

        var loc = LocalizationService.Instance;
        var configPayload = new
        {
            InstallerPath = options.InstallerExePath,
            TargetDir = targetDir,
            AppExePath = Path.Combine(targetDir, "SkyVault.exe"),
            CurrentProcessId = options.CurrentProcessId,
            NeedsElevation = needsElevation,
            CurrentVersion = options.CurrentVersion,
            TargetVersion = options.TargetVersion,
            IsDarkTheme = options.IsDarkTheme,
            WindowLeft = options.WindowLeft,
            WindowTop = options.WindowTop,
            ReadySignalPath = readySignalPath,
            InstallLogPath = installLogPath,
            ConfigPath = configPath,
            ScriptPath = scriptPath,
            WindowTitle = loc["UpdateWindowTitle"],
            Headline = loc.Format("UpdateWindowHeadlineFormat", options.TargetVersion),
            Subtitle = loc.Format("UpdateWindowVersionSubtitleFormat", options.CurrentVersion, options.TargetVersion),
            StepDownload = loc["UpdateStepDownload"],
            StepVerify = loc["UpdateStepVerify"],
            StepInstall = loc["UpdateStepInstall"],
            StepRelaunch = loc["UpdateStepRelaunch"],
            StageWaitingExit = loc["UpdateInstallerWaitingExit"],
            StageWaitingUac = loc["UpdateInstallerWaitingUac"],
            StageInstalling = loc["UpdateInstallerExtracting"],
            StageInstallingFilePrefix = loc["UpdateInstallerFilePrefix"],
            StageFinalizing = loc["UpdateInstallerFinalizing"],
            StageRelaunching = loc["UpdateInstallerRelaunching"],
            StageCompleted = loc["UpdateInstallerCompleted"],
            StageFailedFormat = loc["UpdateInstallerFailedFormat"],
            StageUacCancelled = loc["UpdateInstallerUacCancelled"],
            BtnClose = loc.Close,
            BtnReopen = loc["UpdateInstallerReopenBtn"]
        };

        File.WriteAllText(configPath, JsonSerializer.Serialize(configPayload, JsonOptions), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        File.WriteAllText(scriptPath, BuildVisibleUpdaterScript(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        return (scriptPath, configPath, readySignalPath);
    }

    /// <summary>
    /// Spawns a visible, SkyVault-branded WPF progress window (with automatic Inno Setup /SILENT fallback)
    /// that waits for the current SkyVault process to exit cleanly, installs the update while streaming live
    /// extraction progress, relaunches SkyVault with --post-update, and cleans up temporary files.
    /// </summary>
    public string LaunchVisibleUpdaterAndScheduleRestart(VisibleUpdaterLaunchOptions options)
    {
        var (scriptPath, configPath, readySignalPath) = PrepareVisibleUpdaterFiles(options);

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -STA -WindowStyle Hidden -File \"{scriptPath}\" -ConfigPath \"{configPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });

        return readySignalPath;
    }

    /// <summary>
    /// Backward-compatible wrapper that delegates to the visible updater progress window.
    /// </summary>
    public void LaunchSilentUpdaterAndScheduleRestart(
        string installerExePath,
        int currentProcessId,
        string? customAppDirectory = null)
    {
        string currentVer = GetCurrentVersionString();
        LaunchVisibleUpdaterAndScheduleRestart(new VisibleUpdaterLaunchOptions(
            InstallerExePath: installerExePath,
            CurrentProcessId: currentProcessId,
            CurrentVersion: currentVer,
            TargetVersion: currentVer,
            CustomAppDirectory: customAppDirectory));
    }

    private static string BuildVisibleUpdaterScript()
    {
        return """"
            param(
                [Parameter(Mandatory = $true)]
                [string]$ConfigPath
            )

            $ErrorActionPreference = 'Stop'

            function Remove-TempUpdateFiles {
                param($Cfg)
                Start-Sleep -Milliseconds 600
                foreach ($p in @($Cfg.InstallerPath, $Cfg.InstallLogPath, $Cfg.ReadySignalPath, $Cfg.ConfigPath, $Cfg.ScriptPath)) {
                    if ($p -and (Test-Path -LiteralPath $p)) {
                        Remove-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue
                    }
                }
            }

            if (-not (Test-Path -LiteralPath $ConfigPath)) { exit 1 }
            $cfg = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json

            function Invoke-FallbackSilentUiInstaller {
                param($Cfg)
                for ($i = 0; $i -lt 60; $i++) {
                    $p = Get-Process -Id $Cfg.CurrentProcessId -ErrorAction SilentlyContinue
                    if (-not $p) { break }
                    Start-Sleep -Milliseconds 250
                }
                Start-Sleep -Milliseconds 300
                $argsList = @(
                    '/SILENT',
                    '/SUPPRESSMSGBOXES',
                    '/NORESTART',
                    '/SP-',
                    '/CLOSEAPPLICATIONS',
                    "/DIR=""$($Cfg.TargetDir)"""
                )
                try {
                    if ($Cfg.NeedsElevation) {
                        Start-Process -FilePath $Cfg.InstallerPath -ArgumentList $argsList -Verb RunAs -Wait
                    } else {
                        Start-Process -FilePath $Cfg.InstallerPath -ArgumentList $argsList -Wait
                    }
                } catch { }
                if (Test-Path -LiteralPath $Cfg.AppExePath) {
                    Start-Process -FilePath $Cfg.AppExePath -ArgumentList '--post-update' -WorkingDirectory $Cfg.TargetDir
                }
                Remove-TempUpdateFiles -Cfg $Cfg
            }

            try {
                Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
            } catch {
                try { Set-Content -LiteralPath $cfg.ReadySignalPath -Value 'fallback' -Encoding UTF8 -ErrorAction SilentlyContinue } catch { }
                Invoke-FallbackSilentUiInstaller -Cfg $cfg
                exit 0
            }

            $isDark = [bool]$cfg.IsDarkTheme
            $bgMain       = if ($isDark) { '#0B1220' } else { '#F8FAFC' }
            $bgCard       = if ($isDark) { '#131E32' } else { '#FFFFFF' }
            $borderCard   = if ($isDark) { '#2A3B54' } else { '#CBD5E1' }
            $fgPrimary    = if ($isDark) { '#F8FAFC' } else { '#0F172A' }
            $fgSecondary  = if ($isDark) { '#94A3B8' } else { '#475569' }
            $accentHex    = if ($isDark) { '#38BDF8' } else { '#0284C7' }
            $accentStrong = if ($isDark) { '#0284C7' } else { '#0369A1' }
            $emeraldHex   = if ($isDark) { '#10B981' } else { '#059669' }
            $trackBg      = if ($isDark) { '#1E293B' } else { '#E2E8F0' }
            $errBg        = if ($isDark) { '#2D151B' } else { '#FEF2F2' }
            $errBorder    = if ($isDark) { '#7F1D1D' } else { '#FCA5A5' }
            $errText      = if ($isDark) { '#FCA5A5' } else { '#B91C1C' }

            $xaml = @"
            <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    Width="500"
                    Height="326"
                    WindowStartupLocation="CenterScreen"
                    ResizeMode="NoResize"
                    ShowInTaskbar="True"
                    Background="$bgMain"
                    Foreground="$fgPrimary"
                    FontFamily="Segoe UI">
                <Grid Margin="22,18,22,18">
                    <Grid.RowDefinitions>
                        <RowDefinition Height="Auto" />
                        <RowDefinition Height="Auto" />
                        <RowDefinition Height="*" />
                        <RowDefinition Height="Auto" />
                    </Grid.RowDefinitions>

                    <!-- Header -->
                    <Grid Grid.Row="0" Margin="0,0,0,14">
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width="Auto" />
                            <ColumnDefinition Width="*" />
                            <ColumnDefinition Width="Auto" />
                        </Grid.ColumnDefinitions>
                        <Border Grid.Column="0" Width="38" Height="38" CornerRadius="10" Background="$accentStrong" VerticalAlignment="Center" Margin="0,0,12,0">
                            <Viewbox Width="22" Height="22">
                                <Path Data="M4,2 A2.2,2.2 0 1,0 4,6.4 A2.2,2.2 0 1,0 4,2 Z M20,2 A2.2,2.2 0 1,0 20,6.4 A2.2,2.2 0 1,0 20,2 Z M4,17.6 A2.2,2.2 0 1,0 4,22 A2.2,2.2 0 1,0 4,17.6 Z M20,17.6 A2.2,2.2 0 1,0 20,22 A2.2,2.2 0 1,0 20,17.6 Z M5.6,5.6 L10,10 L14,10 L18.4,5.6 M5.6,18.4 L10,14 L14,14 L18.4,18.4 M9.5,9.5 L14.5,9.5 L15.5,12 L14.5,14.5 L9.5,14.5 L8.5,12 Z"
                                      Stroke="White" StrokeThickness="1.8" Fill="Transparent" />
                            </Viewbox>
                        </Border>
                        <StackPanel Grid.Column="1" VerticalAlignment="Center">
                            <TextBlock x:Name="HeadlineText" FontSize="15.5" FontWeight="Bold" Foreground="$fgPrimary" TextTrimming="CharacterEllipsis" />
                            <TextBlock x:Name="SubtitleText" FontSize="12" Foreground="$fgSecondary" Margin="0,2,0,0" />
                        </StackPanel>
                        <Border Grid.Column="2" Padding="10,4" CornerRadius="12" VerticalAlignment="Center" Background="$bgCard" BorderBrush="$borderCard" BorderThickness="1">
                            <TextBlock x:Name="PercentBadgeText" Text="62%" FontSize="12" FontWeight="Bold" Foreground="$accentHex" />
                        </Border>
                    </Grid>

                    <!-- Steps Card -->
                    <Border Grid.Row="1" Background="$bgCard" BorderBrush="$borderCard" BorderThickness="1" CornerRadius="10" Padding="14,11" Margin="0,0,0,14">
                        <StackPanel>
                            <StackPanel Orientation="Horizontal" Margin="0,0,0,6">
                                <TextBlock x:Name="Step1Mark" Text="[OK]" Width="34" FontSize="11.5" FontWeight="Bold" Foreground="$emeraldHex" />
                                <TextBlock x:Name="Step1Label" FontSize="12" Foreground="$fgSecondary" />
                            </StackPanel>
                            <StackPanel Orientation="Horizontal" Margin="0,0,0,6">
                                <TextBlock x:Name="Step2Mark" Text="[OK]" Width="34" FontSize="11.5" FontWeight="Bold" Foreground="$emeraldHex" />
                                <TextBlock x:Name="Step2Label" FontSize="12" Foreground="$fgSecondary" />
                            </StackPanel>
                            <StackPanel Orientation="Horizontal" Margin="0,0,0,6">
                                <TextBlock x:Name="Step3Mark" Text="[..]" Width="34" FontSize="11.5" FontWeight="Bold" Foreground="$accentHex" />
                                <TextBlock x:Name="Step3Label" FontSize="12" FontWeight="SemiBold" Foreground="$fgPrimary" />
                            </StackPanel>
                            <StackPanel Orientation="Horizontal">
                                <TextBlock x:Name="Step4Mark" Text="[  ]" Width="34" FontSize="11.5" FontWeight="Bold" Foreground="$fgSecondary" />
                                <TextBlock x:Name="Step4Label" FontSize="12" Foreground="$fgSecondary" />
                            </StackPanel>
                        </StackPanel>
                    </Border>

                    <!-- Progress & Live Status -->
                    <StackPanel Grid.Row="2" VerticalAlignment="Top">
                        <TextBlock x:Name="StageText" FontSize="12.5" FontWeight="SemiBold" Foreground="$fgPrimary" TextTrimming="CharacterEllipsis" Margin="0,0,0,8" />
                        <ProgressBar x:Name="MainProgressBar" Minimum="0" Maximum="100" Value="62" Height="10" Background="$trackBg" Foreground="$accentHex" BorderThickness="0" />
                        <TextBlock x:Name="DetailText" FontSize="11" Foreground="$fgSecondary" TextTrimming="CharacterEllipsis" Margin="0,6,0,0" />
                    </StackPanel>

                    <!-- Error Box + Buttons (only on failure) -->
                    <Border x:Name="ErrorPanel" Grid.Row="3" Visibility="Collapsed" Background="$errBg" BorderBrush="$errBorder" BorderThickness="1" CornerRadius="8" Padding="10,8" Margin="0,8,0,0">
                        <Grid>
                            <Grid.ColumnDefinitions>
                                <ColumnDefinition Width="*" />
                                <ColumnDefinition Width="Auto" />
                            </Grid.ColumnDefinitions>
                            <TextBlock x:Name="ErrorText" Grid.Column="0" FontSize="11.5" Foreground="$errText" TextWrapping="Wrap" VerticalAlignment="Center" Margin="0,0,10,0" />
                            <StackPanel Grid.Column="1" Orientation="Horizontal" VerticalAlignment="Center">
                                <Button x:Name="ReopenBtn" Padding="10,5" Margin="0,0,6,0" Background="$accentStrong" Foreground="White" BorderThickness="0" />
                                <Button x:Name="CloseBtn" Padding="10,5" Background="$bgCard" Foreground="$fgPrimary" BorderBrush="$borderCard" BorderThickness="1" />
                            </StackPanel>
                        </Grid>
                    </Border>
                </Grid>
            </Window>
            "@

            $reader = New-Object System.Xml.XmlNodeReader ([xml]$xaml)
            $window = [Windows.Markup.XamlReader]::Load($reader)
            $window.Title = $cfg.WindowTitle

            if ($null -ne $cfg.WindowLeft -and $null -ne $cfg.WindowTop) {
                $window.WindowStartupLocation = 'Manual'
                $window.Left = [double]$cfg.WindowLeft
                $window.Top = [double]$cfg.WindowTop
            }

            $headlineText     = $window.FindName('HeadlineText')
            $subtitleText     = $window.FindName('SubtitleText')
            $percentBadgeText = $window.FindName('PercentBadgeText')
            $step1Mark        = $window.FindName('Step1Mark')
            $step1Label       = $window.FindName('Step1Label')
            $step2Mark        = $window.FindName('Step2Mark')
            $step2Label       = $window.FindName('Step2Label')
            $step3Mark        = $window.FindName('Step3Mark')
            $step3Label       = $window.FindName('Step3Label')
            $step4Mark        = $window.FindName('Step4Mark')
            $step4Label       = $window.FindName('Step4Label')
            $stageText        = $window.FindName('StageText')
            $mainProgressBar  = $window.FindName('MainProgressBar')
            $detailText       = $window.FindName('DetailText')
            $errorPanel       = $window.FindName('ErrorPanel')
            $errorText        = $window.FindName('ErrorText')
            $reopenBtn        = $window.FindName('ReopenBtn')
            $closeBtn         = $window.FindName('CloseBtn')

            $brushConverter = New-Object System.Windows.Media.BrushConverter
            $emeraldBrush   = $brushConverter.ConvertFromString($emeraldHex)
            $accentBrush    = $brushConverter.ConvertFromString($accentHex)
            $primaryBrush   = $brushConverter.ConvertFromString($fgPrimary)
            $secondaryBrush = $brushConverter.ConvertFromString($fgSecondary)

            $headlineText.Text = $cfg.Headline
            $subtitleText.Text = $cfg.Subtitle
            $step1Label.Text   = $cfg.StepDownload
            $step2Label.Text   = $cfg.StepVerify
            $step3Label.Text   = $cfg.StepInstall
            $step4Label.Text   = $cfg.StepRelaunch
            $stageText.Text    = $cfg.StageWaitingExit
            $reopenBtn.Content = $cfg.BtnReopen
            $closeBtn.Content  = $cfg.BtnClose

            $state = [hashtable]::Synchronized(@{
                Phase = 'WaitExit'
                WaitTicks = 0
                InstallerProcess = $null
                LastLogOffset = [long]0
                ExtractedCount = 0
                RelaunchTicks = 0
                Finished = $false
                HasError = $false
            })

            function Set-UiProgress {
                param([double]$Pct, [string]$Stage, [string]$Detail = '')
                $clamped = [Math]::Max(0.0, [Math]::Min(100.0, $Pct))
                $mainProgressBar.Value = $clamped
                $percentBadgeText.Text = "$([int][Math]::Round($clamped))%"
                if ($Stage) { $stageText.Text = $Stage }
                $detailText.Text = $Detail
            }

            function Show-UpdateError {
                param([string]$Message)
                $state.HasError = $true
                $state.Finished = $true
                $errorText.Text = $Message
                $errorPanel.Visibility = 'Visible'
                $mainProgressBar.IsIndeterminate = $false
                $window.Height = 382
            }

            $closeBtn.Add_Click({
                $window.Close()
            })

            $reopenBtn.Add_Click({
                if (Test-Path -LiteralPath $cfg.AppExePath) {
                    Start-Process -FilePath $cfg.AppExePath -WorkingDirectory $cfg.TargetDir
                }
                $window.Close()
            })

            $window.Add_Closing({
                param($senderObj, $cancelArgs)
                if (-not $state.Finished) {
                    $cancelArgs.Cancel = $true
                }
            })

            $window.Add_ContentRendered({
                try { Set-Content -LiteralPath $cfg.ReadySignalPath -Value 'ready' -Encoding UTF8 -ErrorAction SilentlyContinue } catch { }
            })

            $timer = New-Object System.Windows.Threading.DispatcherTimer
            $timer.Interval = [TimeSpan]::FromMilliseconds(140)
            $timer.Add_Tick({
                if ($state.Finished) {
                    $timer.Stop()
                    return
                }

                try {
                    if ($state.Phase -eq 'WaitExit') {
                        $state.WaitTicks++
                        $proc = Get-Process -Id $cfg.CurrentProcessId -ErrorAction SilentlyContinue
                        if (-not $proc -or $state.WaitTicks -ge 100) {
                            $state.Phase = 'StartInstaller'
                            Set-UiProgress -Pct 66 -Stage $(if ($cfg.NeedsElevation) { $cfg.StageWaitingUac } else { $cfg.StageInstalling })
                        } else {
                            $pct = [Math]::Min(65, 62 + ($state.WaitTicks * 0.15))
                            Set-UiProgress -Pct $pct -Stage $cfg.StageWaitingExit
                        }
                        return
                    }

                    if ($state.Phase -eq 'StartInstaller') {
                        $argsList = @(
                            '/VERYSILENT',
                            '/SUPPRESSMSGBOXES',
                            '/NORESTART',
                            '/SP-',
                            '/CLOSEAPPLICATIONS',
                            "/DIR=""$($cfg.TargetDir)""",
                            "/LOG=""$($cfg.InstallLogPath)"""
                        )
                        try {
                            if ($cfg.NeedsElevation) {
                                $state.InstallerProcess = Start-Process -FilePath $cfg.InstallerPath -ArgumentList $argsList -Verb RunAs -PassThru
                            } else {
                                $state.InstallerProcess = Start-Process -FilePath $cfg.InstallerPath -ArgumentList $argsList -PassThru
                            }
                            $state.Phase = 'Installing'
                            Set-UiProgress -Pct 68 -Stage $cfg.StageInstalling
                        } catch {
                            $timer.Stop()
                            Show-UpdateError -Message $cfg.StageUacCancelled
                        }
                        return
                    }

                    if ($state.Phase -eq 'Installing') {
                        $ip = $state.InstallerProcess
                        if ($cfg.InstallLogPath -and (Test-Path -LiteralPath $cfg.InstallLogPath)) {
                            try {
                                $fs = [System.IO.FileStream]::new($cfg.InstallLogPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
                                try {
                                    if ($fs.Length -gt $state.LastLogOffset) {
                                        $fs.Seek($state.LastLogOffset, [System.IO.SeekOrigin]::Begin) | Out-Null
                                        $sr = [System.IO.StreamReader]::new($fs, [System.Text.Encoding]::UTF8, $true)
                                        $chunk = $sr.ReadToEnd()
                                        $state.LastLogOffset = $fs.Position
                                        $lastFile = ''
                                        foreach ($line in ($chunk -split "`r?`n")) {
                                            if ($line -match 'Dest filename:\s*(.+)$') {
                                                $state.ExtractedCount++
                                                $lastFile = [System.IO.Path]::GetFileName($Matches[1].Trim())
                                            }
                                        }
                                        $pct = 68.0 + (25.0 * (1.0 - [Math]::Exp(-$state.ExtractedCount / 110.0)))
                                        if ($lastFile) {
                                            Set-UiProgress -Pct $pct -Stage $cfg.StageInstalling -Detail "$($cfg.StageInstallingFilePrefix) $lastFile"
                                        } else {
                                            Set-UiProgress -Pct $pct -Stage $cfg.StageInstalling -Detail $detailText.Text
                                        }
                                    }
                                } finally {
                                    $fs.Dispose()
                                }
                            } catch { }
                        }

                        if ($null -ne $ip -and $ip.HasExited) {
                            $exitCode = $ip.ExitCode
                            if ($exitCode -eq 0) {
                                $step3Mark.Text = '[OK]'
                                $step3Mark.Foreground = $emeraldBrush
                                $step3Label.FontWeight = 'Normal'
                                $step3Label.Foreground = $secondaryBrush
                                $step4Mark.Text = '[..]'
                                $step4Mark.Foreground = $accentBrush
                                $step4Label.FontWeight = 'SemiBold'
                                $step4Label.Foreground = $primaryBrush
                                Set-UiProgress -Pct 96 -Stage $cfg.StageRelaunching -Detail $cfg.StageFinalizing

                                if (Test-Path -LiteralPath $cfg.AppExePath) {
                                    Start-Process -FilePath $cfg.AppExePath -ArgumentList '--post-update' -WorkingDirectory $cfg.TargetDir
                                }
                                $state.Phase = 'Relaunching'
                            } else {
                                $timer.Stop()
                                $msg = [string]::Format($cfg.StageFailedFormat, $exitCode)
                                Show-UpdateError -Message $msg
                            }
                        }
                        return
                    }

                    if ($state.Phase -eq 'Relaunching') {
                        $state.RelaunchTicks++
                        if ($state.RelaunchTicks -ge 4) {
                            $step4Mark.Text = '[OK]'
                            $step4Mark.Foreground = $emeraldBrush
                            $mainProgressBar.Foreground = $emeraldBrush
                            $percentBadgeText.Foreground = $emeraldBrush
                            Set-UiProgress -Pct 100 -Stage $cfg.StageCompleted -Detail ''
                        }
                        if ($state.RelaunchTicks -ge 10) {
                            $state.Finished = $true
                            $timer.Stop()
                            $window.Close()
                        }
                        return
                    }
                } catch {
                    $timer.Stop()
                    Show-UpdateError -Message $_.Exception.Message
                }
            })

            try {
                $timer.Start()
                $null = $window.ShowDialog()
            } finally {
                $timer.Stop()
                Remove-TempUpdateFiles -Cfg $cfg
            }
            """";
    }
}
