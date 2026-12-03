using SkyVault.Core.Data;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed class StagingAndCleanupService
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
        await CopyFileWithProgressAsync(item.LocalFilePath, destPrimary, copyProgress, cancellationToken);

        if (!string.IsNullOrWhiteSpace(item.Md5Checksum))
        {
            string stagedMd5 = await StreamingHashService.ComputeFileMd5Async(destPrimary, null, cancellationToken);
            if (!string.Equals(stagedMd5, item.Md5Checksum, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(destPrimary);
                throw new InvalidDataException($"Verifikasi integritas salinan Staging gagal untuk {item.FileName}.");
            }
        }

        PreserveCaptureTimestampsSafe(destPrimary, item.CaptureTimeLocal);

        if (!string.IsNullOrWhiteSpace(item.LocalSrtPath) && File.Exists(item.LocalSrtPath))
        {
            string destSrt = Path.Combine(stagingRootFolder, $"{uniquePrefix}_{Path.GetFileName(item.LocalSrtPath)}");
            await CopyFileWithProgressAsync(item.LocalSrtPath, destSrt, null, cancellationToken);
            PreserveCaptureTimestampsSafe(destSrt, item.CaptureTimeLocal);
        }

        return destPrimary;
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

    public void CleanStagedCopyIfPresent(UploadJobRecord job)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(job.StagingPath) && File.Exists(job.StagingPath))
            {
                File.Delete(job.StagingPath);
                string srtCandidate = Path.ChangeExtension(job.StagingPath, ".SRT");
                if (File.Exists(srtCandidate)) File.Delete(srtCandidate);
            }
        }
        catch
        {
            // Ignore locked file; next cleanup cycle will sweep
        }
    }

    public FreeUpSpacePlan BuildFreeUpSpacePlan(
        string driveRoot,
        IReadOnlyList<UnifiedFootageItem> catalog)
    {
        var itemsOnDrive = string.IsNullOrWhiteSpace(driveRoot)
            ? catalog.Where(i => !string.IsNullOrWhiteSpace(i.LocalFilePath)).ToList()
            : catalog.Where(i => !string.IsNullOrWhiteSpace(i.LocalFilePath) &&
                                 i.LocalFilePath.StartsWith(driveRoot, StringComparison.OrdinalIgnoreCase)).ToList();

        var verified = new List<FreeUpSpaceCandidate>();
        int lockedCount = 0;
        long lockedBytes = 0;

        foreach (var item in itemsOnDrive)
        {
            // STRICT ZERO-DATA-LOSS GUARD:
            // Must be SyncedBoth, have non-empty LocalFilePath, non-empty CloudFileId,
            // positive SizeBytes, non-empty Md5Checksum, AND exact MD5 match between Local & Cloud!
            bool isStrictlyVerified =
                item.SyncStatus == FootageSyncStatus.SyncedBoth &&
                !string.IsNullOrWhiteSpace(item.LocalFilePath) &&
                File.Exists(item.LocalFilePath) &&
                !string.IsNullOrWhiteSpace(item.CloudFileId) &&
                !string.IsNullOrWhiteSpace(item.CloudAccountId) &&
                item.SizeBytes > 0 &&
                !string.IsNullOrWhiteSpace(item.Md5Checksum) &&
                string.Equals(item.Md5Checksum, item.CloudMd5Checksum, StringComparison.OrdinalIgnoreCase);

            if (!isStrictlyVerified)
            {
                lockedCount++;
                lockedBytes += item.SizeBytes;
                continue;
            }

            long primaryLen = new FileInfo(item.LocalFilePath!).Length;
            if (primaryLen != item.SizeBytes)
            {
                lockedCount++;
                lockedBytes += primaryLen;
                continue;
            }

            long proxyBytes = !string.IsNullOrWhiteSpace(item.LocalProxyPath) && File.Exists(item.LocalProxyPath)
                ? new FileInfo(item.LocalProxyPath).Length
                : 0;

            // Only delete local .SRT if cloud copy also has companion .SRT or user synced it
            string? srtToDelete = item.CloudHasCompanionSrt && !string.IsNullOrWhiteSpace(item.LocalSrtPath) && File.Exists(item.LocalSrtPath)
                ? item.LocalSrtPath
                : null;
            long srtBytes = srtToDelete is not null ? new FileInfo(srtToDelete).Length : 0;

            verified.Add(new FreeUpSpaceCandidate
            {
                Item = item,
                PrimaryPath = item.LocalFilePath!,
                PrimaryBytes = primaryLen,
                ProxyPath = proxyBytes > 0 ? item.LocalProxyPath : null,
                ProxyBytes = proxyBytes,
                SrtPath = srtToDelete,
                SrtBytes = srtBytes,
                VerifiedCloudAccountEmail = item.CloudAccountEmail ?? string.Empty,
                VerifiedCloudFileId = item.CloudFileId!,
                VerifiedMd5 = item.Md5Checksum
            });
        }

        return new FreeUpSpacePlan
        {
            DriveRoot = driveRoot,
            VerifiedCandidates = verified,
            LockedUnuploadedCount = lockedCount,
            LockedUnuploadedBytes = lockedBytes
        };
    }

    public async Task<(int DeletedClips, long FreedBytes, int SkippedLiveCheck)> ExecuteFreeUpSpaceAsync(
        FreeUpSpacePlan plan,
        bool verifyLiveAgainstServer,
        Func<string, string, long, string, CancellationToken, Task<bool>>? liveVerifier,
        IProgress<(int Current, int Total, string FileName)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        int deletedClips = 0;
        long freedBytes = 0;
        int skipped = 0;
        int total = plan.VerifiedCandidates.Count;
        int current = 0;

        foreach (var candidate in plan.VerifiedCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            current++;
            progress?.Report((current, total, candidate.Item.FileName));

            // Re-verify checksum invariance right before deletion
            if (!string.Equals(candidate.Item.Md5Checksum, candidate.Item.CloudMd5Checksum, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(candidate.VerifiedMd5))
            {
                skipped++;
                continue;
            }

            if (verifyLiveAgainstServer && liveVerifier is not null)
            {
                bool stillSafeOnServer = await liveVerifier(
                    candidate.Item.CloudAccountId!,
                    candidate.VerifiedCloudFileId,
                    candidate.PrimaryBytes,
                    candidate.VerifiedMd5,
                    cancellationToken);

                if (!stillSafeOnServer)
                {
                    skipped++;
                    continue;
                }
            }

            if (File.Exists(candidate.PrimaryPath))
            {
                File.Delete(candidate.PrimaryPath);
                freedBytes += candidate.PrimaryBytes;
            }

            if (!string.IsNullOrWhiteSpace(candidate.ProxyPath) && File.Exists(candidate.ProxyPath))
            {
                File.Delete(candidate.ProxyPath);
                freedBytes += candidate.ProxyBytes;
            }

            if (!string.IsNullOrWhiteSpace(candidate.SrtPath) && File.Exists(candidate.SrtPath))
            {
                File.Delete(candidate.SrtPath);
                freedBytes += candidate.SrtBytes;
            }

            candidate.Item.LocalFilePath = null;
            candidate.Item.LocalProxyPath = null;
            if (candidate.SrtPath is not null)
            {
                candidate.Item.LocalSrtPath = null;
            }
            candidate.Item.SyncStatus = FootageSyncStatus.CloudOnly;
            deletedClips++;
        }

        return (deletedClips, freedBytes, skipped);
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
