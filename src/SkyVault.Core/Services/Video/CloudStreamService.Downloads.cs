using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed partial class CloudStreamService
{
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
