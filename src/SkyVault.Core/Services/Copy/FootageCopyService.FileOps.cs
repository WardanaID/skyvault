using System.Diagnostics;
using System.Security.Cryptography;

namespace SkyVault.Core.Services;

public sealed partial class FootageCopyService
{
    private static async Task<(string TargetPath, bool AlreadyIdentical, string ResolvedMd5)> ResolveDestinationFilePathAsync(
        string destDirFull,
        string originalFileName,
        long expectedSizeBytes,
        string expectedMd5,
        string? localSourceForMd5Fallback,
        CancellationToken ct)
    {
        string primaryCandidate = Path.Combine(destDirFull, originalFileName);
        if (!File.Exists(primaryCandidate))
        {
            return (primaryCandidate, false, expectedMd5);
        }

        string effectiveMd5 = expectedMd5;

        var existingAtPrimary = new FileInfo(primaryCandidate);
        if (expectedSizeBytes > 0 && existingAtPrimary.Length == expectedSizeBytes)
        {
            if (string.IsNullOrWhiteSpace(effectiveMd5) && !string.IsNullOrWhiteSpace(localSourceForMd5Fallback) && File.Exists(localSourceForMd5Fallback))
            {
                effectiveMd5 = await StreamingHashService.ComputeFileMd5Async(localSourceForMd5Fallback, null, ct).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(effectiveMd5))
            {
                string destMd5 = await StreamingHashService.ComputeFileMd5Async(primaryCandidate, null, ct).ConfigureAwait(false);
                if (string.Equals(destMd5, effectiveMd5, StringComparison.OrdinalIgnoreCase))
                {
                    return (primaryCandidate, true, effectiveMd5);
                }
            }
        }

        string baseName = Path.GetFileNameWithoutExtension(originalFileName);
        string ext = Path.GetExtension(originalFileName);
        for (int counter = 1; counter < 10_000; counter++)
        {
            string numbered = Path.Combine(destDirFull, $"{baseName} ({counter}){ext}");
            if (!File.Exists(numbered))
            {
                return (numbered, false, effectiveMd5);
            }

            var numberedInfo = new FileInfo(numbered);
            if (expectedSizeBytes > 0 && numberedInfo.Length == expectedSizeBytes && !string.IsNullOrWhiteSpace(effectiveMd5))
            {
                string numberedMd5 = await StreamingHashService.ComputeFileMd5Async(numbered, null, ct).ConfigureAwait(false);
                if (string.Equals(numberedMd5, effectiveMd5, StringComparison.OrdinalIgnoreCase))
                {
                    return (numbered, true, effectiveMd5);
                }
            }
        }

        return (Path.Combine(destDirFull, $"{baseName}_{Guid.NewGuid():N}{ext}"), false, effectiveMd5);
    }

    private static async Task<string> CopyFileToTempWithMd5AndProgressAsync(
        string sourcePath,
        string tempDestPath,
        string expectedMd5,
        Action<(long BytesCopied, long TotalBytes, double SpeedBytesPerSec)>? onProgress,
        CancellationToken ct)
    {
        const int BufferSize = 1024 * 1024;
        long total = new FileInfo(sourcePath).Length;
        long copied = 0;
        long lastTick = 0;
        byte[] buffer = new byte[BufferSize];
        var sw = Stopwatch.StartNew();

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

        try
        {
            await using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var dst = new FileStream(tempDestPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous))
            {
                int read;
                while ((read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    md5.AppendData(buffer, 0, read);
                    copied += read;

                    long now = Environment.TickCount64;
                    if (now - lastTick >= 90 || copied >= total)
                    {
                        lastTick = now;
                        double sec = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                        onProgress?.Invoke((copied, total, copied / sec));
                    }
                }

                await dst.FlushAsync(ct).ConfigureAwait(false);
            }

            if (copied != total)
            {
                throw new IOException($"Ukuran penyalinan tidak lengkap ({copied}/{total} byte) untuk {Path.GetFileName(sourcePath)}.");
            }

            string computedMd5 = Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(expectedMd5) &&
                !string.Equals(computedMd5, expectedMd5, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Verifikasi integritas salinan gagal untuk {Path.GetFileName(sourcePath)}.");
            }

            return computedMd5;
        }
        catch
        {
            try { if (File.Exists(tempDestPath)) File.Delete(tempDestPath); } catch { }
            throw;
        }
    }

    private static async Task<string?> CopyCompanionIfPresentAsync(
        string? companionSourcePath,
        string destDirFull,
        string targetBaseName,
        DateTime captureTimeLocal,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(companionSourcePath) || !File.Exists(companionSourcePath))
        {
            return null;
        }

        try
        {
            string srcFull = Path.GetFullPath(companionSourcePath);
            string ext = Path.GetExtension(srcFull);
            string destCompanion = Path.Combine(destDirFull, $"{targetBaseName}{ext}");

            if (string.Equals(srcFull, destCompanion, StringComparison.OrdinalIgnoreCase) || File.Exists(destCompanion))
            {
                return destCompanion;
            }

            string tempCompanion = Path.Combine(destDirFull, $".skyvault_comp_{Guid.NewGuid():N}.part");
            try
            {
                await using (var src = new FileStream(srcFull, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await using (var dst = new FileStream(tempCompanion, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.Asynchronous))
                {
                    await src.CopyToAsync(dst, 256 * 1024, ct).ConfigureAwait(false);
                }

                PreserveCaptureTimestampsSafe(tempCompanion, captureTimeLocal);
                File.Move(tempCompanion, destCompanion);
                return destCompanion;
            }
            finally
            {
                try { if (File.Exists(tempCompanion)) File.Delete(tempCompanion); } catch { }
            }
        }
        catch
        {
            return null;
        }
    }

    private static Task CopyAdjacentThumbSidecarIfPresentAsync(
        string primarySourcePath,
        string destDirFull,
        string targetBaseName,
        DateTime captureTimeLocal,
        CancellationToken ct)
    {
        try
        {
            string? srcDir = Path.GetDirectoryName(primarySourcePath);
            if (string.IsNullOrWhiteSpace(srcDir)) return Task.CompletedTask;

            string baseName = Path.GetFileNameWithoutExtension(primarySourcePath);
            string thmCandidate = Path.Combine(srcDir, $"{baseName}.THM");
            if (!File.Exists(thmCandidate))
            {
                thmCandidate = Path.Combine(srcDir, $"{baseName}.thm");
                if (!File.Exists(thmCandidate)) return Task.CompletedTask;
            }

            return CopyCompanionIfPresentAsync(thmCandidate, destDirFull, targetBaseName, captureTimeLocal, ct);
        }
        catch
        {
            return Task.CompletedTask;
        }
    }

    private static bool PathsEqualNormalized(string? pathA, string? pathB)
    {
        if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB)) return false;
        string normA = Path.GetFullPath(pathA).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normB = Path.GetFullPath(pathB).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase);
    }

    private static void PreserveCaptureTimestampsSafe(string filePath, DateTime captureTimeLocal)
    {
        if (!FootageTimestampResolver.IsPlausibleCaptureTime(captureTimeLocal)) return;
        try
        {
            DateTime utc = FootageTimestampResolver.NormalizeUtcCaptureTime(captureTimeLocal);
            File.SetCreationTimeUtc(filePath, utc);
            File.SetLastWriteTimeUtc(filePath, utc);
        }
        catch
        {
            // Non-fatal if target filesystem blocks timestamp updates
        }
    }
}
