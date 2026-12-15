using SkyVault.Core.Data;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public enum StagingCleanupDecision
{
    NoStagingFile,
    DeletedAfterCloudVerification,
    DeletedBecauseSourceVerifiedIntact,
    PreservedAsOnlyRemainingCopy,
    PreservedByCancelPolicy,
    DeferredFileLocked
}

public sealed record StagingCleanupResult(
    StagingCleanupDecision Decision,
    string? StagingPath,
    bool WasDeleted,
    string? Reason = null);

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
                CloudStreamService.IsRealGoogleDriveFileId(item.CloudFileId) &&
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

    /// <summary>
    /// Deletes verified local footage copies ONLY after mandatory live server verification succeeds
    /// for each file (fail-closed on network/API errors, local size drift, or server mismatch).
    /// </summary>
    public async Task<(int DeletedClips, long FreedBytes, int SkippedLiveCheck)> ExecuteFreeUpSpaceAsync(
        FreeUpSpacePlan plan,
        Func<string, string, long, string, CancellationToken, Task<bool>> liveVerifier,
        IProgress<(int Current, int Total, string FileName)>? progress = null,
        CancellationToken cancellationToken = default,
        Action<Action>? dispatchToUi = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(liveVerifier);

        SynchronizationContext? callerSyncContext = SynchronizationContext.Current;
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

            // Re-verify checksum and Drive file identity invariance right before deletion
            if (!string.Equals(candidate.Item.Md5Checksum, candidate.Item.CloudMd5Checksum, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(candidate.VerifiedMd5) ||
                string.IsNullOrWhiteSpace(candidate.Item.CloudAccountId) ||
                !CloudStreamService.IsRealGoogleDriveFileId(candidate.VerifiedCloudFileId) ||
                candidate.PrimaryBytes <= 0 ||
                !File.Exists(candidate.PrimaryPath))
            {
                skipped++;
                continue;
            }

            long currentLocalBytes;
            try
            {
                currentLocalBytes = new FileInfo(candidate.PrimaryPath).Length;
            }
            catch
            {
                skipped++;
                continue;
            }

            if (currentLocalBytes != candidate.PrimaryBytes)
            {
                AppDiagnosticsLogger.LogWarning(
                    "FreeUpSpace",
                    $"Ukuran file lokal berubah sebelum penghapusan (rencana={candidate.PrimaryBytes}, aktual={currentLocalBytes}) — dilewati demi keamanan.",
                    candidate.Item.FileName);
                skipped++;
                continue;
            }

            // MANDATORY LIVE SERVER VERIFICATION (fail-closed on false or any exception)
            bool stillSafeOnServer;
            try
            {
                stillSafeOnServer = await liveVerifier(
                    candidate.Item.CloudAccountId!,
                    candidate.VerifiedCloudFileId,
                    candidate.PrimaryBytes,
                    candidate.VerifiedMd5,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.LogWarning(
                    "FreeUpSpace",
                    $"Verifikasi live Google Drive gagal ({ex.Message}) — penghapusan dilewati (fail-closed).",
                    candidate.Item.FileName);
                stillSafeOnServer = false;
            }

            if (!stillSafeOnServer)
            {
                skipped++;
                continue;
            }

            if (!File.Exists(candidate.PrimaryPath))
            {
                skipped++;
                continue;
            }

            try
            {
                File.Delete(candidate.PrimaryPath);
                freedBytes += candidate.PrimaryBytes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppDiagnosticsLogger.LogWarning(
                    "FreeUpSpace",
                    $"File lokal sedang digunakan/terkunci ({ex.Message}) — dilewati.",
                    candidate.Item.FileName);
                skipped++;
                continue;
            }

            bool clearProxy = true;
            if (!string.IsNullOrWhiteSpace(candidate.ProxyPath) && File.Exists(candidate.ProxyPath))
            {
                try
                {
                    File.Delete(candidate.ProxyPath);
                    freedBytes += candidate.ProxyBytes;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    clearProxy = false;
                    AppDiagnosticsLogger.LogWarning(
                        "FreeUpSpace",
                        $"File proxy lokal sedang digunakan/terkunci ({ex.Message}) — tetap dibiarkan.",
                        Path.GetFileName(candidate.ProxyPath));
                }
            }

            bool clearSrt = false;
            if (!string.IsNullOrWhiteSpace(candidate.SrtPath))
            {
                if (File.Exists(candidate.SrtPath))
                {
                    try
                    {
                        File.Delete(candidate.SrtPath);
                        freedBytes += candidate.SrtBytes;
                        clearSrt = true;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        AppDiagnosticsLogger.LogWarning(
                            "FreeUpSpace",
                            $"File telemetri .SRT lokal sedang digunakan/terkunci ({ex.Message}) — tetap dibiarkan.",
                            Path.GetFileName(candidate.SrtPath));
                    }
                }
                else
                {
                    clearSrt = true;
                }
            }

            var item = candidate.Item;
            void ApplyDeletedStateToModel()
            {
                item.LocalFilePath = null;
                if (clearProxy)
                {
                    item.LocalProxyPath = null;
                }
                if (clearSrt)
                {
                    item.LocalSrtPath = null;
                }
                item.SyncStatus = FootageSyncStatus.CloudOnly;
            }

            // Observable UnifiedFootageItem instances are bound via WinUI {x:Bind Mode=OneWay}.
            // Never mutate their observable properties on a ThreadPool continuation after ConfigureAwait(false).
            if (dispatchToUi is not null)
            {
                dispatchToUi(ApplyDeletedStateToModel);
            }
            else if (callerSyncContext is not null && !ReferenceEquals(SynchronizationContext.Current, callerSyncContext))
            {
                await InvokeOnSyncContextAsync(callerSyncContext, ApplyDeletedStateToModel).ConfigureAwait(false);
            }
            else
            {
                ApplyDeletedStateToModel();
            }

            deletedClips++;
        }

        return (deletedClips, freedBytes, skipped);
    }

    private static Task InvokeOnSyncContextAsync(SynchronizationContext context, Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(_ =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }, null);
        return tcs.Task;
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
