using System.Diagnostics;
using System.Security.Cryptography;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed partial class AppUpdateService
{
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
}
