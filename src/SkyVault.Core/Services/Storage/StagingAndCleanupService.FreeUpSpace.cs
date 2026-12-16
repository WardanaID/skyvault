using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed partial class StagingAndCleanupService
{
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
}
