using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
/// Self-contained GitHub Releases auto-updater for SkyVault.
/// - Queries public GitHub Releases API (WardanaID/skyvault) without requiring user tokens.
/// - Streams installer download with live throughput telemetry.
/// - Verifies cryptographic SHA-256 integrity against SHA256SUMS.txt (when present) and PE MZ signature.
/// - Launches silent Inno Setup in-place self-upgrade and automatically restarts SkyVault.
/// </summary>
public sealed class AppUpdateService
{
    public const string DefaultRepoOwner = "WardanaID";
    public const string DefaultRepoName = "skyvault";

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

    public AppUpdateService(string repoOwner = DefaultRepoOwner, string repoName = DefaultRepoName)
    {
        _repoOwner = repoOwner;
        _repoName = repoName;
        _updatesStagingDir = Path.Combine(Path.GetTempPath(), "SkyVaultUpdates");
    }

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

            using var resp = await UpdateHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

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
        if (string.IsNullOrWhiteSpace(release.InstallerDownloadUrl))
        {
            throw new InvalidOperationException(LocalizationService.Instance["UpdateInstallerMissing"]);
        }

        Directory.CreateDirectory(_updatesStagingDir);
        string fileName = !string.IsNullOrWhiteSpace(release.InstallerFileName)
            ? release.InstallerFileName!
            : $"SkyVault-Setup-v{release.LatestVersion}-win-x64.exe";

        string targetPath = Path.Combine(_updatesStagingDir, $"v{release.LatestVersion}_{fileName}");
        string partPath = $"{targetPath}.part";

        try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }

        progress?.Report(new UpdateDownloadProgress(0, release.InstallerSizeBytes, 0, LocalizationService.Instance["UpdateConnectingDownload"]));

        using (var req = new HttpRequestMessage(HttpMethod.Get, release.InstallerDownloadUrl))
        {
            req.Headers.TryAddWithoutValidation("User-Agent", $"SkyVault-Desktop/{release.CurrentVersion}");
            using var resp = await UpdateHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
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

        // Verify valid Windows PE MZ header
        byte[] mz = new byte[2];
        await using (var checkFs = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            int n = await checkFs.ReadAsync(mz, ct).ConfigureAwait(false);
            if (n < 2 || mz[0] != (byte)'M' || mz[1] != (byte)'Z')
            {
                try { File.Delete(partPath); } catch { }
                throw new InvalidDataException(LocalizationService.Instance["UpdateInvalidPeError"]);
            }
        }

        // Verify cryptographic SHA-256 hash when SHA256SUMS.txt is attached to the GitHub Release
        if (!string.IsNullOrWhiteSpace(release.ChecksumsDownloadUrl) && !string.IsNullOrWhiteSpace(release.InstallerFileName))
        {
            progress?.Report(new UpdateDownloadProgress(
                release.InstallerSizeBytes,
                release.InstallerSizeBytes,
                0,
                LocalizationService.Instance["UpdateVerifyingSha256"]));

            using var sumReq = new HttpRequestMessage(HttpMethod.Get, release.ChecksumsDownloadUrl);
            sumReq.Headers.TryAddWithoutValidation("User-Agent", $"SkyVault-Desktop/{release.CurrentVersion}");
            using var sumResp = await UpdateHttp.SendAsync(sumReq, ct).ConfigureAwait(false);
            if (sumResp.IsSuccessStatusCode)
            {
                string sumText = await sumResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                string? expectedSha = ParseExpectedSha256ForAsset(sumText, release.InstallerFileName!);
                if (!string.IsNullOrWhiteSpace(expectedSha))
                {
                    await using var hashFs = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    byte[] hashBytes = await SHA256.HashDataAsync(hashFs, ct).ConfigureAwait(false);
                    string actualSha = Convert.ToHexStringLower(hashBytes);

                    if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(partPath); } catch { }
                        throw new InvalidDataException(LocalizationService.Instance.Format("UpdateSha256MismatchFormat", expectedSha[..12], actualSha[..12]));
                    }
                }
            }
        }

        File.Move(partPath, targetPath, overwrite: true);
        progress?.Report(new UpdateDownloadProgress(
            release.InstallerSizeBytes,
            release.InstallerSizeBytes,
            0,
            LocalizationService.Instance["UpdateIntegrityVerified"]));

        AppDiagnosticsLogger.LogInfo("AutoUpdate", $"Berhasil mengunduh & memverifikasi installer pembaruan v{release.LatestVersion}", fileName);
        return targetPath;
    }

    /// <summary>
    /// Spawns a hidden self-cleaning PowerShell bootstrapper that waits for the current SkyVault process
    /// to exit cleanly, executes Inno Setup silently into the exact current application folder,
    /// relaunches the updated SkyVault.exe, and deletes temporary installer files.
    /// </summary>
    public void LaunchSilentUpdaterAndScheduleRestart(
        string installerExePath,
        int currentProcessId,
        string? customAppDirectory = null)
    {
        string targetDir = (customAppDirectory ?? AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        bool needsElevation =
            (!string.IsNullOrWhiteSpace(programFiles) && targetDir.StartsWith(programFiles, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(programFilesX86) && targetDir.StartsWith(programFilesX86, StringComparison.OrdinalIgnoreCase));

        Directory.CreateDirectory(_updatesStagingDir);
        string scriptPath = Path.Combine(_updatesStagingDir, $"apply_skyvault_update_{Guid.NewGuid():N}.ps1");

        string escapedInstaller = installerExePath.Replace("'", "''");
        string escapedTargetDir = targetDir.Replace("'", "''");
        string escapedExe = Path.Combine(targetDir, "SkyVault.exe").Replace("'", "''");
        string verbPart = needsElevation ? "-Verb RunAs " : string.Empty;

        string psScript = $$"""
            $ErrorActionPreference = 'SilentlyContinue'
            for ($i = 0; $i -lt 60; $i++) {
                $p = Get-Process -Id {{currentProcessId}} -ErrorAction SilentlyContinue
                if (-not $p) { break }
                Start-Sleep -Milliseconds 250
            }
            Start-Sleep -Milliseconds 300
            $argsList = @(
                '/VERYSILENT',
                '/SUPPRESSMSGBOXES',
                '/NORESTART',
                '/SP-',
                '/CLOSEAPPLICATIONS',
                "/DIR={{escapedTargetDir}}"
            )
            Start-Process -FilePath '{{escapedInstaller}}' -ArgumentList $argsList {{verbPart}}-Wait
            if (Test-Path '{{escapedExe}}') {
                Start-Process -FilePath '{{escapedExe}}' -WorkingDirectory '{{escapedTargetDir}}'
            }
            Start-Sleep -Seconds 2
            Remove-Item -LiteralPath '{{escapedInstaller}}' -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue
            """;

        File.WriteAllText(scriptPath, psScript, Encoding.UTF8);

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }
}
