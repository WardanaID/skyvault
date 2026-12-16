using SkyVault.Core.Data;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed partial class StagingAndCleanupService
{
    private readonly SkyVaultDatabase _database;

    public StagingAndCleanupService(SkyVaultDatabase database)
    {
        _database = database;
    }

    public async Task<string> StageItemToPcAsync(
        UnifiedFootageItem item,
        string stagingRootFolder,
        IProgress<double>? copyProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(item.LocalFilePath) || !File.Exists(item.LocalFilePath))
        {
            throw new FileNotFoundException("File sumber di kartu memori tidak ditemukan.", item.LocalFilePath);
        }

        Directory.CreateDirectory(stagingRootFolder);
        string uniquePrefix = !string.IsNullOrWhiteSpace(item.Md5Checksum) && item.Md5Checksum.Length >= 8
            ? item.Md5Checksum[..8]
            : Guid.NewGuid().ToString("N")[..8];

        string destPrimary = Path.Combine(stagingRootFolder, $"{uniquePrefix}_{item.FileName}");
        string partPrimary = $"{destPrimary}.part";
        string? partSrt = null;

        try
        {
            TryDeleteFileSafe(partPrimary);
            await CopyFileWithProgressAsync(item.LocalFilePath, partPrimary, copyProgress, cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(item.Md5Checksum))
            {
                string stagedMd5 = await StreamingHashService.ComputeFileMd5Async(partPrimary, null, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(stagedMd5, item.Md5Checksum, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFileSafe(partPrimary);
                    throw new InvalidDataException($"Verifikasi integritas salinan Staging gagal untuk {item.FileName}.");
                }
            }

            PreserveCaptureTimestampsSafe(partPrimary, item.CaptureTimeLocal);
            File.Move(partPrimary, destPrimary, overwrite: true);

            if (!string.IsNullOrWhiteSpace(item.LocalSrtPath) && File.Exists(item.LocalSrtPath))
            {
                string destSrt = Path.Combine(stagingRootFolder, $"{uniquePrefix}_{Path.GetFileName(item.LocalSrtPath)}");
                partSrt = $"{destSrt}.part";
                TryDeleteFileSafe(partSrt);
                await CopyFileWithProgressAsync(item.LocalSrtPath, partSrt, null, cancellationToken).ConfigureAwait(false);
                PreserveCaptureTimestampsSafe(partSrt, item.CaptureTimeLocal);
                File.Move(partSrt, destSrt, overwrite: true);
            }

            return destPrimary;
        }
        catch
        {
            TryDeleteFileSafe(partPrimary);
            if (partSrt is not null) TryDeleteFileSafe(partSrt);
            throw;
        }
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

    /// <summary>
    /// Cleans a staged Quick Offload file ONLY if the upload job is already verified safe on Google Drive.
    /// Never deletes an unverified staged file (use <see cref="CleanStagedCopyOnCancelAsync"/> for cancel flows).
    /// </summary>
    public StagingCleanupResult CleanStagedCopyIfPresent(UploadJobRecord job)
    {
        if (string.IsNullOrWhiteSpace(job.StagingPath) || !File.Exists(job.StagingPath))
        {
            return new StagingCleanupResult(StagingCleanupDecision.NoStagingFile, job.StagingPath, WasDeleted: false);
        }

        bool isVerifiedSynced =
            job.Status is FootageSyncStatus.SyncedBoth or FootageSyncStatus.CloudOnly &&
            !string.IsNullOrWhiteSpace(job.Md5Checksum);

        if (!isVerifiedSynced)
        {
            AppDiagnosticsLogger.LogWarning(
                "Staging",
                $"Menolak menghapus file staging yang belum terverifikasi di cloud: {job.StagingPath}",
                job.FileName);
            return new StagingCleanupResult(
                StagingCleanupDecision.PreservedAsOnlyRemainingCopy,
                job.StagingPath,
                WasDeleted: false,
                Reason: "Upload not verified on Google Drive.");
        }

        return DeleteStagedFileAndSidecar(job.StagingPath, StagingCleanupDecision.DeletedAfterCloudVerification);
    }

    /// <summary>
    /// Deletes a staged copy ONLY after verifying the uploaded Google Drive record has a genuine Drive ID,
    /// matching byte size, and matching MD5 checksum.
    /// </summary>
    public StagingCleanupResult CleanStagedCopyAfterVerifiedUpload(
        UploadJobRecord job,
        CloudFileRecord? verifiedCloudRecord)
    {
        if (string.IsNullOrWhiteSpace(job.StagingPath) || !File.Exists(job.StagingPath))
        {
            return new StagingCleanupResult(StagingCleanupDecision.NoStagingFile, job.StagingPath, WasDeleted: false);
        }

        bool cloudVerified =
            verifiedCloudRecord is not null &&
            CloudStreamService.IsRealGoogleDriveFileId(verifiedCloudRecord.DriveFileId) &&
            verifiedCloudRecord.SizeBytes > 0 &&
            !string.IsNullOrWhiteSpace(verifiedCloudRecord.Md5Checksum) &&
            (job.SizeBytes <= 0 || verifiedCloudRecord.SizeBytes == job.SizeBytes) &&
            (string.IsNullOrWhiteSpace(job.Md5Checksum) ||
             string.Equals(verifiedCloudRecord.Md5Checksum, job.Md5Checksum, StringComparison.OrdinalIgnoreCase));

        if (!cloudVerified)
        {
            AppDiagnosticsLogger.LogWarning(
                "Staging",
                $"File staging dipertahankan karena metadata verifikasi cloud belum lengkap/cocok: {job.StagingPath}",
                job.FileName);
            return new StagingCleanupResult(
                StagingCleanupDecision.PreservedAsOnlyRemainingCopy,
                job.StagingPath,
                WasDeleted: false,
                Reason: "Cloud upload verification metadata incomplete or mismatched.");
        }

        return DeleteStagedFileAndSidecar(job.StagingPath, StagingCleanupDecision.DeletedAfterCloudVerification);
    }

    /// <summary>
    /// Protects Quick Offload staging files when a user cancels an upload.
    /// By default (<paramref name="allowDeleteWhenSourceVerifiedIntact"/> = false), staged files are always preserved.
    /// Even when deletion is opted in, the staged file is strictly preserved unless the original source file
    /// on the memory card/PC is physically present, readable, identical in byte size, and identical in MD5 checksum.
    /// </summary>
    public async Task<StagingCleanupResult> CleanStagedCopyOnCancelAsync(
        UploadJobRecord job,
        bool allowDeleteWhenSourceVerifiedIntact = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(job.StagingPath) || !File.Exists(job.StagingPath))
        {
            return new StagingCleanupResult(StagingCleanupDecision.NoStagingFile, job.StagingPath, WasDeleted: false);
        }

        if (!allowDeleteWhenSourceVerifiedIntact)
        {
            AppDiagnosticsLogger.LogInfo(
                "Staging",
                $"Upload dibatalkan — salinan staging dipertahankan aman di {job.StagingPath}",
                job.FileName);
            return new StagingCleanupResult(
                StagingCleanupDecision.PreservedByCancelPolicy,
                job.StagingPath,
                WasDeleted: false,
                Reason: "Staged copy preserved on upload cancellation.");
        }

        bool sourceIntact = await IsOriginalSourceVerifiedIntactAsync(job, cancellationToken).ConfigureAwait(false);
        if (!sourceIntact)
        {
            AppDiagnosticsLogger.LogWarning(
                "Staging",
                $"Upload dibatalkan tetapi sumber asli tidak ditemukan/berubah — salinan staging DILINDUNGI di {job.StagingPath}",
                job.FileName);
            return new StagingCleanupResult(
                StagingCleanupDecision.PreservedAsOnlyRemainingCopy,
                job.StagingPath,
                WasDeleted: false,
                Reason: "Original source is missing, unreadable, or MD5 does not match staged copy.");
        }

        return DeleteStagedFileAndSidecar(job.StagingPath, StagingCleanupDecision.DeletedBecauseSourceVerifiedIntact);
    }

    private static async Task<bool> IsOriginalSourceVerifiedIntactAsync(
        UploadJobRecord job,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(job.SourcePath) ||
                string.IsNullOrWhiteSpace(job.StagingPath) ||
                !File.Exists(job.SourcePath) ||
                !File.Exists(job.StagingPath))
            {
                return false;
            }

            string fullSource = Path.GetFullPath(job.SourcePath);
            string fullStaging = Path.GetFullPath(job.StagingPath);
            if (string.Equals(fullSource, fullStaging, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            long stagingLen = new FileInfo(fullStaging).Length;
            long sourceLen = new FileInfo(fullSource).Length;
            long expectedLen = job.SizeBytes > 0 ? job.SizeBytes : stagingLen;
            if (sourceLen <= 0 || sourceLen != expectedLen || sourceLen != stagingLen)
            {
                return false;
            }

            string expectedMd5 = !string.IsNullOrWhiteSpace(job.Md5Checksum)
                ? job.Md5Checksum
                : await StreamingHashService.ComputeFileMd5Async(fullStaging, null, cancellationToken).ConfigureAwait(false);

            string sourceMd5 = await StreamingHashService.ComputeFileMd5Async(fullSource, null, cancellationToken).ConfigureAwait(false);
            return !string.IsNullOrWhiteSpace(expectedMd5) &&
                   string.Equals(sourceMd5, expectedMd5, StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static StagingCleanupResult DeleteStagedFileAndSidecar(string stagingPath, StagingCleanupDecision successDecision)
    {
        try
        {
            File.Delete(stagingPath);
            string srtUpper = Path.ChangeExtension(stagingPath, ".SRT");
            if (File.Exists(srtUpper)) File.Delete(srtUpper);
            string srtLower = Path.ChangeExtension(stagingPath, ".srt");
            if (!string.Equals(srtLower, srtUpper, StringComparison.OrdinalIgnoreCase) && File.Exists(srtLower))
            {
                File.Delete(srtLower);
            }
            return new StagingCleanupResult(successDecision, stagingPath, WasDeleted: true);
        }
        catch (Exception ex)
        {
            return new StagingCleanupResult(
                StagingCleanupDecision.DeferredFileLocked,
                stagingPath,
                WasDeleted: false,
                Reason: ex.Message);
        }
    }

    private static void TryDeleteFileSafe(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }

    private static async Task CopyFileWithProgressAsync(
        string sourcePath,
        string destPath,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        const int BufferSize = 1024 * 1024;
        long total = new FileInfo(sourcePath).Length;
        long copied = 0;
        byte[] buffer = new byte[BufferSize];

        await using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous);

        int read;
        while ((read = await src.ReadAsync(buffer, ct)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
            copied += read;
            if (total > 0)
            {
                progress?.Report((copied * 100.0) / total);
            }
        }
    }
}
