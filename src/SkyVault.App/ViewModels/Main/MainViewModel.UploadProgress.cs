using System.Diagnostics;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.ViewModels;

public sealed partial class MainViewModel
{
    private async Task<UploadExecutionInput> EnsureJobMd5ComputedAsync(
        UploadJobRecord nextJob,
        UploadExecutionInput execInput,
        UnifiedFootageItem? linkedItem,
        int displayIndex,
        int displayTotal,
        CancellationToken ct)
    {
        string fileToHash = !string.IsNullOrWhiteSpace(execInput.StagingPath) && File.Exists(execInput.StagingPath)
            ? execInput.StagingPath
            : execInput.SourcePath;

        string activeMd5 = execInput.Md5Checksum;
        if (!string.IsNullOrWhiteSpace(activeMd5) || !File.Exists(fileToHash))
        {
            return execInput;
        }

        var hashSw = Stopwatch.StartNew();
        long lastHashUiTick = 0;

        RunOnUi(() =>
        {
            nextJob.Status = FootageSyncStatus.Uploading;
            nextJob.StageText = Loc["Stage1HashingMd5"];
            UploadWidgetHeaderText = Loc.Format("UploadHeaderProgressFormat", displayIndex, displayTotal);
            CurrentUploadingFileName = execInput.FileName;
            CurrentUploadingPercentText = "0%";
            CurrentUploadingStageText = Loc["Stage1HashingMd5"];
            CurrentUploadingBytesText = $"0 B / {UnifiedFootageItem.FormatBytes(execInput.SizeBytes)}";
            CurrentUploadingElapsedText = Loc.Format("ElapsedFormat", "00:00");
            CurrentUploadingFileDetail = Loc.Format("TargetEmailFormat", execInput.TargetAccountEmail);
            CurrentUploadingFileProgress = 0;
            IsCurrentFileIndeterminate = false;
        });

        var hashProgress = new Progress<double>(pct =>
        {
            long now = Environment.TickCount64;
            if (now - lastHashUiTick < 90 && pct < 99.9) return;
            lastHashUiTick = now;

            long hashedBytes = (long)(execInput.SizeBytes * (pct / 100.0));
            RunOnUi(() =>
            {
                CurrentUploadingFileProgress = pct;
                CurrentUploadingPercentText = $"{pct:0}%";
                CurrentUploadingStageText = Loc.Format("Stage1HashingMd5PctFormat", (int)Math.Round(pct));
                CurrentUploadingBytesText = $"{UnifiedFootageItem.FormatBytes(hashedBytes)} / {UnifiedFootageItem.FormatBytes(execInput.SizeBytes)}";
                CurrentUploadingElapsedText = $"MD5 {FormatDuration(hashSw.Elapsed.TotalSeconds)}";
            });
        });

        activeMd5 = await StreamingHashService.ComputeFileMd5Async(fileToHash, hashProgress, ct).ConfigureAwait(false);
        execInput = execInput with { Md5Checksum = activeMd5 };

        await Database.UpdateUploadJobStateByIdAsync(
            execInput.JobId,
            execInput.SizeBytes,
            nextJob.BytesSent,
            activeMd5,
            execInput.ResumableSessionUri,
            FootageSyncStatus.Uploading,
            null).ConfigureAwait(false);

        string resolvedMd5 = activeMd5;
        RunOnUi(() =>
        {
            nextJob.Md5Checksum = resolvedMd5;
            if (linkedItem is not null) linkedItem.Md5Checksum = resolvedMd5;
        });

        return execInput;
    }

    private Action<TransferProgressSnapshot> CreateCoalescedUploadProgressCallback(
        UploadJobRecord nextJob,
        UploadExecutionInput execInput,
        UnifiedFootageItem? linkedItem,
        int displayIndex,
        int displayTotal)
    {
        // Coalesced trailing-edge UI dispatcher so ZERO stage transitions or final 100% ticks are ever dropped!
        object snapLock = new();
        TransferProgressSnapshot latestSnap = default;
        TransferStage lastDispatchedStage = TransferStage.Preparing;
        string lastDispatchedDetail = string.Empty;
        long lastDispatchedBytes = -1;
        long lastUiDispatchTick = 0;
        bool uiDispatchQueued = false;

        void DispatchLatestSnapshotToUi()
        {
            TransferProgressSnapshot snap;
            lock (snapLock)
            {
                snap = latestSnap;
                uiDispatchQueued = false;
                lastUiDispatchTick = Environment.TickCount64;
                lastDispatchedStage = snap.Stage;
                lastDispatchedDetail = snap.DetailMessage ?? string.Empty;
                lastDispatchedBytes = snap.BytesSent;
            }

            RunOnUi(() =>
            {
                nextJob.SizeBytes = snap.TotalBytes;
                nextJob.BytesSent = snap.BytesSent;
                if (snap.SpeedBytesPerSec > 1.0)
                {
                    nextJob.SpeedBytesPerSec = snap.SpeedBytesPerSec;
                    _latestActiveSpeedBps = snap.SpeedBytesPerSec;
                    ActiveSpeedText = $"{UnifiedFootageItem.FormatBytes((long)snap.SpeedBytesPerSec)}/s";
                }

                double pct = snap.TotalBytes > 0
                    ? Math.Clamp((snap.BytesSent * 100.0) / snap.TotalBytes, 0.0, 100.0)
                    : 0.0;

                string stageDesc = snap.Stage switch
                {
                    TransferStage.ConnectingDrive => string.IsNullOrWhiteSpace(snap.DetailMessage)
                        ? Loc["Stage2PreparingFolder"]
                        : Loc.Format("Stage2PrefixFormat", snap.DetailMessage),
                    TransferStage.UploadingStream => !string.IsNullOrWhiteSpace(snap.DetailMessage)
                        ? Loc.Format("Stage2PrefixFormat", snap.DetailMessage)
                        : Loc.Format("Stage2StreamingChunkFormat", snap.CurrentChunk, snap.TotalChunks),
                    TransferStage.UploadingCompanionSrt => Loc["Stage3UploadingSrt"],
                    TransferStage.VerifyingServerMd5 => string.IsNullOrWhiteSpace(snap.DetailMessage)
                        ? Loc["Stage3VerifyingMd5"]
                        : Loc.Format("Stage3PrefixFormat", snap.DetailMessage),
                    TransferStage.Completed => Loc["StageCompletedVerified"],
                    _ => Loc["StageProcessingTransfer"]
                };

                string perFileEta = snap.EtaSeconds.HasValue && snap.EtaSeconds.Value > 0
                    ? FormatEtaText(snap.EtaSeconds.Value)
                    : (snap.Stage is TransferStage.VerifyingServerMd5 or TransferStage.UploadingCompanionSrt ? Loc["EtaAlmostDone"] : string.Empty);

                nextJob.StageText = stageDesc;
                nextJob.EtaLabel = perFileEta;

                if (linkedItem is not null)
                {
                    bool statusChanged = linkedItem.SyncStatus != FootageSyncStatus.Uploading;
                    linkedItem.SyncStatus = FootageSyncStatus.Uploading;
                    linkedItem.UploadProgressPercent = pct;
                    if (statusChanged)
                    {
                        RefreshTimelineGroupMetadataOnUi();
                    }
                }

                bool indeterminate = snap.Stage == TransferStage.ConnectingDrive && snap.BytesSent == 0;
                UploadWidgetHeaderText = Loc.Format("UploadHeaderProgressFormat", displayIndex, displayTotal);
                CurrentUploadingFileName = execInput.FileName;
                IsCurrentFileIndeterminate = indeterminate;
                CurrentUploadingFileProgress = indeterminate ? 0 : pct;
                CurrentUploadingPercentText = $"{pct:0.0}%";
                CurrentUploadingStageText = stageDesc;
                CurrentUploadingBytesText = $"{UnifiedFootageItem.FormatBytes(snap.BytesSent)} / {UnifiedFootageItem.FormatBytes(snap.TotalBytes)}";
                CurrentUploadingElapsedText = Loc.Format("ElapsedFormat", FormatDuration(snap.ElapsedSeconds));
                CurrentUploadingFileDetail = execInput.HasSrt()
                    ? Loc.Format("TargetEmailWithSrtFormat", execInput.TargetAccountEmail)
                    : Loc.Format("TargetEmailFormat", execInput.TargetAccountEmail);

                RefreshStagingAndQueueMetrics();
                TrayService.UpdateStatus(
                    $"SkyVault - {execInput.FileName} ({pct:0.0}%) @ {ActiveSpeedText}",
                    false);
            });
        }

        return snap =>
        {
            bool shouldSchedule = false;
            lock (snapLock)
            {
                latestSnap = snap;
                long now = Environment.TickCount64;
                bool urgent = snap.Stage != lastDispatchedStage ||
                              (snap.BytesSent >= snap.TotalBytes && lastDispatchedBytes < snap.TotalBytes) ||
                              !string.Equals(snap.DetailMessage ?? string.Empty, lastDispatchedDetail, StringComparison.Ordinal);
                if (!uiDispatchQueued && (urgent || now - lastUiDispatchTick >= 180))
                {
                    uiDispatchQueued = true;
                    shouldSchedule = true;
                }
            }

            if (shouldSchedule)
            {
                DispatchLatestSnapshotToUi();
            }
        };
    }

    private void HandleCompletedUploadOnUi(
        UploadJobRecord nextJob,
        UploadExecutionInput execInput,
        GoogleAccountProfile targetAcc,
        UnifiedFootageItem? linkedItem,
        CloudFileRecord cloudRecord)
    {
        bool localStillExists = File.Exists(execInput.SourcePath);
        FootageSyncStatus doneStatus = localStillExists ? FootageSyncStatus.SyncedBoth : FootageSyncStatus.CloudOnly;

        RunOnUi(() =>
        {
            nextJob.BytesSent = cloudRecord.SizeBytes;
            nextJob.Status = doneStatus;
            nextJob.ErrorMessage = null;
            nextJob.StageText = Loc["StageVerified100"];
            nextJob.EtaLabel = Loc["StatusDone"];

            RunningAndQueuedJobs.Remove(nextJob);
            CompletedJobs.Insert(0, nextJob);

            if (linkedItem is not null)
            {
                linkedItem.CloudFileId = cloudRecord.DriveFileId;
                linkedItem.CloudAccountId = cloudRecord.AccountId;
                linkedItem.CloudAccountEmail = cloudRecord.AccountEmail;
                linkedItem.CloudFolderPath = cloudRecord.RelativeFolderPath;
                linkedItem.CloudMd5Checksum = cloudRecord.Md5Checksum;
                linkedItem.CloudWebViewLink = cloudRecord.WebViewLink;
                linkedItem.CloudHasCompanionSrt = cloudRecord.HasCompanionSrt;
                linkedItem.SyncStatus = doneStatus;
                linkedItem.UploadProgressPercent = 100;

                if (linkedItem.Latitude.HasValue && linkedItem.Longitude.HasValue)
                {
                    var driveGeoEntries = new List<(string CacheKey, double Latitude, double Longitude, string LocationName)>
                    {
                        ($"DRIVE::{cloudRecord.DriveFileId}", linkedItem.Latitude.Value, linkedItem.Longitude.Value, linkedItem.LocationName ?? string.Empty)
                    };
                    _ = Task.Run(() => Database.UpsertFootageGeoBatchAsync(driveGeoEntries));
                }

                if (linkedItem.HasFavoriteOrTags || execInput.InitialIsFavorite || (execInput.InitialTags is { Count: > 0 }))
                {
                    ReconcileLabelsAfterUpload(linkedItem, execInput, targetAcc, cloudRecord);
                }
            }

            if (targetAcc.IndexedClipCount >= 0)
            {
                targetAcc.IndexedClipCount++;
            }
            targetAcc.QuotaUsedBytes += cloudRecord.SizeBytes;

            FootageComparisonEngine.UpdateRemovableDriveMetrics(RemovableDrives, _masterCatalog);
            AllCount = _masterCatalog.Count;
            PendingCount = _masterCatalog.Count(i => i.IsPendingUpload || i.IsActivelyTransferring);
            SyncedCount = _masterCatalog.Count(i => i.IsSyncedSafe);
            OnSdCount = _masterCatalog.Count(i => i.HasLocalSource);
            RefreshTimelineGroupMetadataOnUi();
            RefreshStagingAndQueueMetrics();
        });
    }

    private void ReconcileLabelsAfterUpload(
        UnifiedFootageItem linkedItem,
        UploadExecutionInput execInput,
        GoogleAccountProfile targetAcc,
        CloudFileRecord cloudRecord)
    {
        var updatedKeys = FootageLabelEngine.BuildIdentityKeys(linkedItem, includeFallbackSignature: true);
        bool isFav = linkedItem.IsFavorite;
        var tagSnap = linkedItem.Tags.ToList();
        bool unchangedFromInitial = isFav == execInput.InitialIsFavorite &&
            tagSnap.Count == (execInput.InitialTags?.Count ?? 0) &&
            tagSnap.SequenceEqual(execInput.InitialTags ?? [], StringComparer.OrdinalIgnoreCase);
        DateTime effectiveTs = unchangedFromInitial && execInput.InitialLabelsUpdatedUtc.HasValue
            ? execInput.InitialLabelsUpdatedUtc.Value
            : DateTime.UtcNow;
        int initialChunks = unchangedFromInitial && (isFav || tagSnap.Count > 0)
            ? FootageLabelEngine.PackTagsIntoDriveChunks(tagSnap).Count
            : 0;
        bool needsCloudPatch = !unchangedFromInitial && CloudStreamService.IsRealGoogleDriveFileId(cloudRecord.DriveFileId);
        var accountSnap = targetAcc;
        string uploadedDriveId = cloudRecord.DriveFileId;

        _ = Task.Run(async () =>
        {
            string? savedId = null;
            await _labelSaveLock.WaitAsync().ConfigureAwait(false);
            try
            {
                savedId = await Database.SaveFootageLabelStateAsync(
                    updatedKeys,
                    isFav,
                    tagSnap,
                    updatedUtc: effectiveTs,
                    markPendingCloudSync: needsCloudPatch).ConfigureAwait(false);

                if (!needsCloudPatch && !string.IsNullOrWhiteSpace(savedId))
                {
                    await Database.MarkFootageLabelCloudSyncedAsync(savedId, effectiveTs, initialChunks).ConfigureAwait(false);
                }
            }
            catch
            {
            }
            finally
            {
                _labelSaveLock.Release();
            }

            if (needsCloudPatch && !string.IsNullOrWhiteSpace(savedId))
            {
                ScheduleDebouncedCloudLabelPush(accountSnap, uploadedDriveId);
            }
        });
    }

    private async Task HandleFailedUploadAsync(
        UploadJobRecord nextJob,
        UploadExecutionInput execInput,
        UnifiedFootageItem? linkedItem,
        Exception ex)
    {
        string fullDetails = ex is DriveUploadException due
            ? due.FullDiagnosticDetail
            : ex.ToString();

        if (ex is not DriveUploadException)
        {
            AppDiagnosticsLogger.LogError("Upload", ex.Message, execInput.FileName, null, ex);
        }

        await Database.UpdateUploadJobStateByIdAsync(
            execInput.JobId,
            execInput.SizeBytes,
            nextJob.BytesSent,
            execInput.Md5Checksum,
            nextJob.ResumableSessionUri,
            FootageSyncStatus.Error,
            ex.Message).ConfigureAwait(false);

        RunOnUi(() =>
        {
            nextJob.Status = FootageSyncStatus.Error;
            nextJob.SpeedBytesPerSec = 0;
            nextJob.ErrorMessage = ex.Message;
            nextJob.FullErrorDetails = fullDetails;
            nextJob.StageText = Loc["StageFailedActionHint"];

            RunningAndQueuedJobs.Remove(nextJob);
            FailedJobs.Insert(0, nextJob);
            if (linkedItem is not null)
            {
                linkedItem.SyncStatus = FootageSyncStatus.Error;
                linkedItem.StatusMessage = ex.Message;
            }

            _latestActiveSpeedBps = 0;
            ActiveSpeedText = Loc["StatusStopped"];
            UploadWidgetHeaderText = Loc["UploadErrorHeader"];
            CurrentUploadingStageText = Loc["UploadErrorStageHint"];
            CurrentUploadingFileDetail = ex.Message;
            IsCurrentFileIndeterminate = false;
            RefreshTimelineGroupMetadataOnUi();
            RefreshStagingAndQueueMetrics();
        });
    }
}
