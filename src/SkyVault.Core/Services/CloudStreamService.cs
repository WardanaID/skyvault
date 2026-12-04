using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

/// <summary>
/// Provides authenticated HTTP Range byte streaming, high-DPI Google Drive thumbnail fetching,
/// and companion .SRT cloud retrieval for both CustomOAuth and Rclone accounts.
/// </summary>
public sealed partial class CloudStreamService
{
    private static readonly HttpClient MediaHttp = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        EnableMultipleHttp2Connections = true,
        ConnectTimeout = TimeSpan.FromSeconds(15)
    })
    {
        Timeout = TimeSpan.FromSeconds(90)
    };

    private readonly GoogleAuthService _authService;
    private readonly RcloneDriveService _rcloneService;
    private readonly string _cloudPreviewCacheDir;

    [GeneratedRegex(@"=s\d+", RegexOptions.Compiled)]
    private static partial Regex ThumbSizeSuffixRegex();

    [GeneratedRegex(@"^(?:sv_)?\d{12,}_[0-9a-f]{32}$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex LegacySyntheticIdRegex();

    /// <summary>
    /// Validates whether an ID is a genuine Google Drive Base64Url file ID (which legitimately contains '-' and '_')
    /// vs a local synthetic placeholder ID ("localfallback:..." or legacy "{AccountId}_{GuidN}").
    /// </summary>
    public static bool IsRealGoogleDriveFileId(string? driveFileId)
    {
        if (string.IsNullOrWhiteSpace(driveFileId) || driveFileId.Length < 8) return false;
        if (driveFileId.Contains(':', StringComparison.Ordinal) || driveFileId.Contains('/', StringComparison.Ordinal)) return false;
        if (LegacySyntheticIdRegex().IsMatch(driveFileId)) return false;
        return true;
    }

    public CloudStreamService(
        GoogleAuthService authService,
        RcloneDriveService rcloneService,
        string? customCacheRoot = null)
    {
        _authService = authService;
        _rcloneService = rcloneService;
        string root = customCacheRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkyVault");
        _cloudPreviewCacheDir = Path.Combine(root, "CloudPreviewCache");
        Directory.CreateDirectory(_cloudPreviewCacheDir);
    }

    public async Task<string> GetAccessTokenAsync(
        GoogleAccountProfile account,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (account.IsRcloneProvider)
        {
            return await _rcloneService.GetValidAccessTokenAsync(account.AccountId, forceRefresh, ct).ConfigureAwait(false);
        }

        var (service, credential) = await _authService.CreateDriveClientAsync(account.AccountId, ct).ConfigureAwait(false);
        using (service)
        {
            if (forceRefresh)
            {
                await credential.RefreshTokenAsync(ct).ConfigureAwait(false);
            }
            return await credential.GetAccessTokenForRequestAsync(cancellationToken: ct).ConfigureAwait(false);
        }
    }

    public async Task<byte[]> DownloadByteRangeAsync(
        GoogleAccountProfile account,
        string driveFileId,
        long startInclusive,
        long endInclusive,
        CancellationToken ct = default)
    {
        string url = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(driveFileId)}?alt=media";

        using var resp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
            token =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Headers.Range = new RangeHeaderValue(startInclusive, endInclusive);
                return req;
            },
            (force, tokenCt) => GetAccessTokenAsync(account, force, tokenCt),
            null,
            ct,
            fileName: driveFileId,
            operationLabel: $"StreamRange {startInclusive}-{endInclusive}").ConfigureAwait(false);

        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task<string?> TryFetchAndCacheCloudThumbnailAsync(
        GoogleAccountProfile account,
        string driveFileId,
        string destinationJpgPath,
        CancellationToken ct = default)
    {
        if (!IsRealGoogleDriveFileId(driveFileId)) return null;
        if (File.Exists(destinationJpgPath) && new FileInfo(destinationJpgPath).Length > 256)
        {
            return destinationJpgPath;
        }

        try
        {
            string metaUrl = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(driveFileId)}?fields=thumbnailLink";
            using var metaResp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
                token => new HttpRequestMessage(HttpMethod.Get, metaUrl)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                (force, tokenCt) => GetAccessTokenAsync(account, force, tokenCt),
                null,
                ct,
                throwOnFinalFailure: false,
                operationLabel: "GetThumbnailLink").ConfigureAwait(false);

            if (!metaResp.IsSuccessStatusCode) return null;

            string json = await metaResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("thumbnailLink", out var tlEl) || string.IsNullOrWhiteSpace(tlEl.GetString()))
            {
                return null;
            }

            // Upgrade Google's default =s220 thumbnail URL to crisp =s520 widescreen resolution
            string thumbUrl = ThumbSizeSuffixRegex().Replace(tlEl.GetString()!, "=s520");
            string token = await GetAccessTokenAsync(account, false, ct).ConfigureAwait(false);

            using var imgReq = new HttpRequestMessage(HttpMethod.Get, thumbUrl);
            imgReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var imgResp = await MediaHttp.SendAsync(imgReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!imgResp.IsSuccessStatusCode)
            {
                // Some lh3.googleusercontent.com signed URLs reject Bearer headers and work directly without Authorization
                using var signedReq = new HttpRequestMessage(HttpMethod.Get, thumbUrl);
                using var signedResp = await MediaHttp.SendAsync(signedReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!signedResp.IsSuccessStatusCode) return null;

                byte[] signedBytes = await signedResp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (signedBytes.Length <= 256) return null;
                Directory.CreateDirectory(Path.GetDirectoryName(destinationJpgPath)!);
                await File.WriteAllBytesAsync(destinationJpgPath, signedBytes, ct).ConfigureAwait(false);
                return destinationJpgPath;
            }

            byte[] bytes = await imgResp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length <= 256) return null;

            Directory.CreateDirectory(Path.GetDirectoryName(destinationJpgPath)!);
            await File.WriteAllBytesAsync(destinationJpgPath, bytes, ct).ConfigureAwait(false);
            return destinationJpgPath;
        }
        catch
        {
            return null;
        }
    }

    public async Task<string?> TryDownloadCloudPhotoAsync(
        GoogleAccountProfile account,
        string driveFileId,
        string fileName,
        CancellationToken ct = default)
    {
        if (!IsRealGoogleDriveFileId(driveFileId)) return null;
        string ext = Path.GetExtension(fileName);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
        string cachedPath = Path.Combine(_cloudPreviewCacheDir, $"{driveFileId}{ext}");
        if (File.Exists(cachedPath) && new FileInfo(cachedPath).Length > 0)
        {
            return cachedPath;
        }

        try
        {
            string url = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(driveFileId)}?alt=media";
            using var resp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
                token => new HttpRequestMessage(HttpMethod.Get, url)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                (force, tokenCt) => GetAccessTokenAsync(account, force, tokenCt),
                null,
                ct,
                throwOnFinalFailure: false,
                fileName: fileName,
                operationLabel: "DownloadCloudPhoto").ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode) return null;
            byte[] data = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (data.Length == 0) return null;

            await File.WriteAllBytesAsync(cachedPath, data, ct).ConfigureAwait(false);
            return cachedPath;
        }
        catch
        {
            return null;
        }
    }

    public string? TryGetCachedCompanionSrtPath(string? driveVideoFileId)
    {
        if (!IsRealGoogleDriveFileId(driveVideoFileId)) return null;
        string cachedSrt = Path.Combine(_cloudPreviewCacheDir, $"{driveVideoFileId}.srt");
        return File.Exists(cachedSrt) && new FileInfo(cachedSrt).Length > 0 ? cachedSrt : null;
    }

    public async Task<string?> TryFetchCompanionSrtAsync(
        GoogleAccountProfile account,
        string driveVideoFileId,
        string baseName,
        CancellationToken ct = default)
    {
        if (!IsRealGoogleDriveFileId(driveVideoFileId)) return null;
        string cachedSrt = Path.Combine(_cloudPreviewCacheDir, $"{driveVideoFileId}.srt");
        if (File.Exists(cachedSrt) && new FileInfo(cachedSrt).Length > 0)
        {
            return cachedSrt;
        }

        try
        {
            // Look up parent folder of the video file, then find sibling <baseName>.SRT
            string parentUrl = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(driveVideoFileId)}?fields=parents";
            using var parentResp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
                token => new HttpRequestMessage(HttpMethod.Get, parentUrl)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                (force, tokenCt) => GetAccessTokenAsync(account, force, tokenCt),
                null,
                ct,
                throwOnFinalFailure: false,
                operationLabel: "GetVideoParentForSrt").ConfigureAwait(false);

            if (!parentResp.IsSuccessStatusCode) return null;
            string parentJson = await parentResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var parentDoc = JsonDocument.Parse(parentJson);
            if (!parentDoc.RootElement.TryGetProperty("parents", out var pArr) ||
                pArr.ValueKind != JsonValueKind.Array ||
                pArr.GetArrayLength() == 0)
            {
                return null;
            }

            string parentId = pArr[0].GetString() ?? "";
            if (string.IsNullOrWhiteSpace(parentId)) return null;

            string escapedBase = baseName.Replace("\\", "\\\\").Replace("'", "\\'");
            string q = Uri.EscapeDataString($"'{parentId}' in parents and (name = '{escapedBase}.SRT' or name = '{escapedBase}.srt') and trashed = false");
            string listUrl = $"https://www.googleapis.com/drive/v3/files?q={q}&fields=files(id)&pageSize=1";

            using var listResp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
                token => new HttpRequestMessage(HttpMethod.Get, listUrl)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                (force, tokenCt) => GetAccessTokenAsync(account, force, tokenCt),
                null,
                ct,
                throwOnFinalFailure: false,
                operationLabel: "FindCloudSrt").ConfigureAwait(false);

            if (!listResp.IsSuccessStatusCode) return null;
            string listJson = await listResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var listDoc = JsonDocument.Parse(listJson);
            if (!listDoc.RootElement.TryGetProperty("files", out var filesArr) ||
                filesArr.ValueKind != JsonValueKind.Array ||
                filesArr.GetArrayLength() == 0)
            {
                return null;
            }

            string srtId = filesArr[0].GetProperty("id").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(srtId)) return null;

            string dlUrl = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(srtId)}?alt=media";
            using var dlResp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
                token => new HttpRequestMessage(HttpMethod.Get, dlUrl)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                (force, tokenCt) => GetAccessTokenAsync(account, force, tokenCt),
                null,
                ct,
                throwOnFinalFailure: false,
                operationLabel: "DownloadCloudSrt").ConfigureAwait(false);

            if (!dlResp.IsSuccessStatusCode) return null;
            byte[] srtBytes = await dlResp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (srtBytes.Length == 0) return null;

            await File.WriteAllBytesAsync(cachedSrt, srtBytes, ct).ConfigureAwait(false);
            return cachedSrt;
        }
        catch
        {
            return null;
        }
    }

    public async Task<(string ProxyFileId, long SizeBytes, string FileName)?> TryFindCompanionProxyFileAsync(
        GoogleAccountProfile account,
        string driveVideoFileId,
        string baseName,
        CancellationToken ct = default)
    {
        if (!IsRealGoogleDriveFileId(driveVideoFileId)) return null;

        try
        {
            string parentUrl = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(driveVideoFileId)}?fields=parents";
            using var parentResp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
                token => new HttpRequestMessage(HttpMethod.Get, parentUrl)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                (force, tokenCt) => GetAccessTokenAsync(account, force, tokenCt),
                null,
                ct,
                throwOnFinalFailure: false,
                operationLabel: "GetVideoParentForProxy").ConfigureAwait(false);

            if (!parentResp.IsSuccessStatusCode) return null;
            string parentJson = await parentResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var parentDoc = JsonDocument.Parse(parentJson);
            if (!parentDoc.RootElement.TryGetProperty("parents", out var pArr) ||
                pArr.ValueKind != JsonValueKind.Array ||
                pArr.GetArrayLength() == 0)
            {
                return null;
            }

            string parentId = pArr[0].GetString() ?? "";
            if (string.IsNullOrWhiteSpace(parentId)) return null;

            string escapedBase = baseName.Replace("\\", "\\\\").Replace("'", "\\'");
            string q = Uri.EscapeDataString(
                $"'{parentId}' in parents and (name = '{escapedBase}.LRV' or name = '{escapedBase}.lrv' or name = '{escapedBase}.LRF' or name = '{escapedBase}.lrf') and trashed = false");
            string listUrl = $"https://www.googleapis.com/drive/v3/files?q={q}&fields=files(id,name,size)&pageSize=1";

            using var listResp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
                token => new HttpRequestMessage(HttpMethod.Get, listUrl)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                (force, tokenCt) => GetAccessTokenAsync(account, force, tokenCt),
                null,
                ct,
                throwOnFinalFailure: false,
                operationLabel: "FindCloudProxy").ConfigureAwait(false);

            if (!listResp.IsSuccessStatusCode) return null;
            string listJson = await listResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var listDoc = JsonDocument.Parse(listJson);
            if (!listDoc.RootElement.TryGetProperty("files", out var filesArr) ||
                filesArr.ValueKind != JsonValueKind.Array ||
                filesArr.GetArrayLength() == 0)
            {
                return null;
            }

            var f0 = filesArr[0];
            string proxyId = f0.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            string proxyName = f0.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
            long proxySize = f0.TryGetProperty("size", out var sEl) && long.TryParse(sEl.GetString(), out var sv) ? sv : 0;

            if (string.IsNullOrWhiteSpace(proxyId) || proxySize <= 0) return null;
            return (proxyId, proxySize, proxyName);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Streams a primary cloud footage file directly to <paramref name="destinationFilePath"/> with automatic
    /// OAuth token refresh, HTTP Range resume on transient socket drops, on-the-fly MD5 verification, and live speed telemetry.
    /// Falls back to Rclone when <paramref name="driveFileId"/> is a legacy non-Drive synthetic identifier.
    /// </summary>
    public async Task<string> DownloadCloudFileToPathAsync(
        GoogleAccountProfile account,
        string driveFileId,
        string? cloudFolderPath,
        string fileName,
        long expectedSizeBytes,
        string? expectedMd5,
        string destinationFilePath,
        Action<(long BytesTransferred, long TotalBytes, double SpeedBytesPerSec)>? onProgress = null,
        CancellationToken ct = default)
    {
        string? parentDir = Path.GetDirectoryName(destinationFilePath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        if (!IsRealGoogleDriveFileId(driveFileId))
        {
            if (!account.IsRcloneProvider || string.IsNullOrWhiteSpace(cloudFolderPath))
            {
                throw new InvalidOperationException($"ID file Google Drive tidak valid untuk mengunduh '{fileName}'.");
            }

            string tempDir = Path.Combine(parentDir ?? Path.GetTempPath(), $".skyvault_rclone_dl_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                string relPath = $"{cloudFolderPath.Trim('/')}/{fileName}";
                var entry = new DriveExplorerItem
                {
                    Id = driveFileId,
                    Name = fileName,
                    RelativePath = relPath,
                    IsDirectory = false,
                    SizeBytes = expectedSizeBytes
                };

                var rcloneProgress = new Progress<(long Bytes, double Speed)>(p =>
                {
                    long total = expectedSizeBytes > 0 ? expectedSizeBytes : Math.Max(1L, p.Bytes);
                    onProgress?.Invoke((Math.Min(p.Bytes, total), total, p.Speed));
                });

                await _rcloneService.DownloadEntryToLocalFolderAsync(account, entry, tempDir, rcloneProgress, ct).ConfigureAwait(false);

                string downloadedPath = Path.Combine(tempDir, fileName);
                if (!File.Exists(downloadedPath))
                {
                    throw new FileNotFoundException($"File hasil unduhan '{fileName}' tidak ditemukan.", downloadedPath);
                }

                string rcloneMd5 = await StreamingHashService.ComputeFileMd5Async(downloadedPath, null, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(expectedMd5) &&
                    !string.Equals(rcloneMd5, expectedMd5, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Verifikasi MD5 gagal untuk '{fileName}' (diharapkan {expectedMd5}, diterima {rcloneMd5}).");
                }

                if (File.Exists(destinationFilePath))
                {
                    File.Delete(destinationFilePath);
                }
                File.Move(downloadedPath, destinationFilePath);
                return rcloneMd5;
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        const int MaxResumeDrops = 8;
        const int BufferSize = 256 * 1024;
        string url = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(driveFileId)}?alt=media";

        byte[] buffer = new byte[BufferSize];
        var sw = Stopwatch.StartNew();
        long bytesWritten = 0;
        long totalBytes = expectedSizeBytes;
        long lastProgressTick = 0;

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

        try
        {
            await using (var outStream = new FileStream(
                destinationFilePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                BufferSize,
                FileOptions.Asynchronous))
            {
                int dropAttempt = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    long resumeOffset = bytesWritten;

                    using var resp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
                        token =>
                        {
                            var req = new HttpRequestMessage(HttpMethod.Get, url);
                            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                            if (resumeOffset > 0)
                            {
                                req.Headers.Range = new RangeHeaderValue(resumeOffset, null);
                            }
                            return req;
                        },
                        (force, tokenCt) => GetAccessTokenAsync(account, force, tokenCt),
                        null,
                        ct,
                        fileName: fileName,
                        operationLabel: resumeOffset > 0 ? $"DownloadResume @{resumeOffset}" : "DownloadStream").ConfigureAwait(false);

                    // If server ignored Range and returned 200 OK from byte 0, reset file & MD5 state cleanly
                    if (resumeOffset > 0 && resp.StatusCode == HttpStatusCode.OK)
                    {
                        outStream.Position = 0;
                        outStream.SetLength(0);
                        bytesWritten = 0;
                        _ = md5.GetHashAndReset();
                    }

                    if (totalBytes <= 0 && resp.Content.Headers.ContentLength.HasValue)
                    {
                        totalBytes = bytesWritten + resp.Content.Headers.ContentLength.Value;
                    }

                    try
                    {
                        await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                        while (true)
                        {
                            using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            readTimeoutCts.CancelAfter(TimeSpan.FromSeconds(60));

                            int read = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length), readTimeoutCts.Token).ConfigureAwait(false);
                            if (read <= 0) break;

                            await outStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            md5.AppendData(buffer, 0, read);
                            bytesWritten += read;

                            long now = Environment.TickCount64;
                            if (now - lastProgressTick >= 100 || (totalBytes > 0 && bytesWritten >= totalBytes))
                            {
                                lastProgressTick = now;
                                double elapsedSec = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                                double speedBps = bytesWritten / elapsedSec;
                                long effectiveTotal = totalBytes > 0 ? Math.Max(totalBytes, bytesWritten) : bytesWritten;
                                onProgress?.Invoke((bytesWritten, effectiveTotal, speedBps));
                            }
                        }

                        // Completed EOF cleanly unless truncated before known expectedSizeBytes
                        if (expectedSizeBytes > 0 && bytesWritten < expectedSizeBytes)
                        {
                            throw new IOException($"Stream unduhan terputus sebelum selesai ({bytesWritten}/{expectedSizeBytes} byte).");
                        }

                        break;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        dropAttempt++;
                        if (dropAttempt > MaxResumeDrops)
                        {
                            throw new IOException($"Gagal mengunduh '{fileName}' setelah {MaxResumeDrops} percobaan pemulihan koneksi: {ex.Message}", ex);
                        }

                        AppDiagnosticsLogger.LogRetry(
                            "Download",
                            $"Koneksi stream terputus pada {UnifiedFootageItem.FormatBytes(bytesWritten)}, melanjutkan unduhan ({dropAttempt}/{MaxResumeDrops})...",
                            fileName,
                            ex.Message);
                        await Task.Delay(Math.Min(5000, 600 * dropAttempt), ct).ConfigureAwait(false);
                    }
                }

                await outStream.FlushAsync(ct).ConfigureAwait(false);
            }

            if (expectedSizeBytes > 0 && bytesWritten != expectedSizeBytes)
            {
                throw new InvalidDataException(
                    $"Ukuran file unduhan '{fileName}' tidak cocok ({bytesWritten} byte vs {expectedSizeBytes} byte di server).");
            }

            string computedMd5 = Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(expectedMd5) &&
                !string.Equals(computedMd5, expectedMd5, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Verifikasi integritas MD5 gagal untuk '{fileName}' (lokal: {computedMd5}, cloud: {expectedMd5}).");
            }

            return computedMd5;
        }
        catch
        {
            try { if (File.Exists(destinationFilePath)) File.Delete(destinationFilePath); } catch { }
            throw;
        }
    }
}
