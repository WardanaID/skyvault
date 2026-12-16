using System.Diagnostics;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.ViewModels;

public sealed partial class MainViewModel
{
    private void EnsureUploadWorkerRunning()
    {
        lock (_queueSync)
        {
            if (_workerRunning) return;
            _workerCts = new CancellationTokenSource();
            _workerRunning = true;
        }
        _ = Task.Run(() => ProcessUploadQueueAsync(_workerCts.Token));
    }

    private Task<List<UploadJobRecord>> SnapshotRunningJobsOnUiAsync()
    {
        var tcs = new TaskCompletionSource<List<UploadJobRecord>>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUi(() => tcs.TrySetResult(RunningAndQueuedJobs.ToList()));
        return tcs.Task;
    }

    private Task<(UploadJobRecord? Job, UploadExecutionInput? Input, GoogleAccountProfile? Account)> AcquireNextUploadContextOnUiAsync()
    {
        var tcs = new TaskCompletionSource<(UploadJobRecord?, UploadExecutionInput?, GoogleAccountProfile?)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        RunOnUi(() =>
        {
            var nextJob = RunningAndQueuedJobs.FirstOrDefault(j =>
                j.Status is FootageSyncStatus.Queued or FootageSyncStatus.Paused or FootageSyncStatus.Uploading or FootageSyncStatus.Staging);

            if (nextJob is null)
            {
                tcs.TrySetResult((null, null, null));
                return;
            }

            var targetAcc = Accounts.FirstOrDefault(a => a.AccountId == nextJob.TargetAccountId) ?? ActiveTargetAccount;
            if (targetAcc is null)
            {
                tcs.TrySetResult((nextJob, null, null));
                return;
            }

            var linked = _masterCatalog.FirstOrDefault(i =>
                string.Equals(i.LocalFilePath, nextJob.SourcePath, StringComparison.OrdinalIgnoreCase));

            DateTime resolvedCaptureLocal = nextJob.CaptureTimeLocal;
            if (!FootageTimestampResolver.IsPlausibleCaptureTime(resolvedCaptureLocal) &&
                linked is not null &&
                FootageTimestampResolver.IsPlausibleCaptureTime(linked.CaptureTimeLocal))
            {
                resolvedCaptureLocal = linked.CaptureTimeLocal;
            }

            var input = new UploadExecutionInput(
                nextJob.JobId,
                nextJob.FileName,
                nextJob.SourcePath,
                nextJob.CompanionSrtPath,
                nextJob.StagingPath,
                nextJob.UseStaging,
                nextJob.SizeBytes,
                nextJob.Md5Checksum,
                targetAcc.AccountId,
                targetAcc.Email,
                targetAcc.RootFolderId,
                targetAcc.RootFolderName,
                targetAcc.AuthProvider,
                nextJob.SessionLabel,
                resolvedCaptureLocal,
                nextJob.ResumableSessionUri,
                InitialIsFavorite: linked?.IsFavorite ?? false,
                InitialTags: linked is { HasTags: true } ? linked.Tags.ToList() : null,
                InitialLabelsUpdatedUtc: linked is { HasFavoriteOrTags: true } ? DateTime.UtcNow : null);

            tcs.TrySetResult((nextJob, input, targetAcc));
        });

        return tcs.Task;
    }

    private async Task ProcessUploadQueueAsync(CancellationToken ct)
    {
        try
        {
            // Phase 1: Quick Offload to PC Staging if requested
            await RunQuickOffloadStagingPhaseAsync(ct).ConfigureAwait(false);

            // Phase 2: Direct Resumable Streaming Upload with Real-Time 100ms Socket Telemetry
            while (!ct.IsCancellationRequested && !IsQueuePaused)
            {
                var (nextJob, execInput, targetAcc) = await AcquireNextUploadContextOnUiAsync().ConfigureAwait(false);
                if (nextJob is null) break;

                if (execInput is null || targetAcc is null)
                {
                    RunOnUi(() =>
                    {
                        nextJob.Status = FootageSyncStatus.Error;
                        nextJob.ErrorMessage = Loc["ErrTargetAccountMissing"];
                        RunningAndQueuedJobs.Remove(nextJob);
                        FailedJobs.Insert(0, nextJob);
                        RefreshStagingAndQueueMetrics();
                    });
                    break;
                }

                await ExecuteSingleUploadJobAsync(nextJob, execInput, targetAcc, ct).ConfigureAwait(false);
            }

            var remainingAfterLoop = await SnapshotRunningJobsOnUiAsync().ConfigureAwait(false);
            if (!IsQueuePaused && remainingAfterLoop.Count == 0 && _sessionCompletedJobs > 0)
            {
                int finishedCount = _sessionCompletedJobs;
                RunOnUi(() =>
                {
                    _latestActiveSpeedBps = 0;
                    ActiveSpeedText = Loc["StatusDone"];
                    UploadWidgetHeaderText = Loc.Format("UploadAllFinishedHeaderFormat", finishedCount);
                    CurrentUploadingFileName = Loc["UploadAllMd5Matched"];
                    CurrentUploadingPercentText = "100%";
                    CurrentUploadingStageText = Loc["UploadSavedSafeInDrive"];
                    CurrentUploadingBytesText = UnifiedFootageItem.FormatBytes(_sessionCompletedBytes);
                    CurrentUploadingElapsedText = Loc["StatusVerified"];
                    CurrentUploadingFileProgress = 100;
                    OverallQueueProgress = 100;
                    IsCurrentFileIndeterminate = false;
                    RebuildFilteredGroupsOnUi();
                });

                TrayService.UpdateStatus(Loc["TraySyncAllDoneStatus"], false);
                TrayService.ShowNotification(
                    Loc["TraySyncDoneTitle"],
                    Loc.Format("TraySyncDoneBodyFormat", finishedCount));
                _ = Task.Run(() => HealAccountsMetadataInBackgroundAsync());
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            lock (_queueSync)
            {
                _workerRunning = false;
            }
            RunOnUi(RefreshStagingAndQueueMetrics);
        }
    }

    private async Task RunQuickOffloadStagingPhaseAsync(CancellationToken ct)
    {
        var snapshotForStaging = await SnapshotRunningJobsOnUiAsync().ConfigureAwait(false);
        var stagingBatch = snapshotForStaging.Where(j => j.UseStaging && string.IsNullOrWhiteSpace(j.StagingPath)).ToList();
        if (stagingBatch.Count == 0) return;

        int stgIdx = 0;
        foreach (var job in stagingBatch)
        {
            ct.ThrowIfCancellationRequested();
            stgIdx++;
            var linkedItem = _masterCatalog.FirstOrDefault(i =>
                string.Equals(i.LocalFilePath, job.SourcePath, StringComparison.OrdinalIgnoreCase));

            if (linkedItem is null) continue;

            int capturedIdx = stgIdx;
            string sourcePath = job.SourcePath;
            string existingMd5 = job.Md5Checksum;
            long jobSize = job.SizeBytes;

            RunOnUi(() =>
            {
                job.Status = FootageSyncStatus.Staging;
                job.StageText = Loc.Format("QuickOffloadHeaderFormat", capturedIdx, stagingBatch.Count);
                linkedItem.SyncStatus = FootageSyncStatus.Staging;
                UploadWidgetHeaderText = Loc.Format("QuickOffloadHeaderFormat", capturedIdx, stagingBatch.Count);
                CurrentUploadingFileName = job.FileName;
                CurrentUploadingStageText = Loc["StageCopyingSdToPc"];
                IsCurrentFileIndeterminate = false;
            });

            if (string.IsNullOrWhiteSpace(existingMd5))
            {
                existingMd5 = await StreamingHashService.ComputeFileMd5Async(sourcePath, null, ct).ConfigureAwait(false);
                string resolvedHash = existingMd5;
                RunOnUi(() =>
                {
                    job.Md5Checksum = resolvedHash;
                    linkedItem.Md5Checksum = resolvedHash;
                });
            }

            var stgSw = Stopwatch.StartNew();
            long lastUiTick = 0;
            var progress = new Progress<double>(pct =>
            {
                long now = Environment.TickCount64;
                if (now - lastUiTick >= 100 || pct >= 99.9)
                {
                    lastUiTick = now;
                    long copiedBytes = (long)(jobSize * (pct / 100.0));
                    double sec = Math.Max(0.1, stgSw.Elapsed.TotalSeconds);
                    double copyBps = copiedBytes / sec;
                    RunOnUi(() =>
                    {
                        linkedItem.UploadProgressPercent = pct;
                        CurrentUploadingFileProgress = pct;
                        CurrentUploadingPercentText = $"{pct:0.0}%";
                        CurrentUploadingBytesText = $"{UnifiedFootageItem.FormatBytes(copiedBytes)} / {UnifiedFootageItem.FormatBytes(jobSize)}";
                        CurrentUploadingElapsedText = Loc.Format("ElapsedFormat", FormatDuration(stgSw.Elapsed.TotalSeconds));
                        ActiveSpeedText = $"{UnifiedFootageItem.FormatBytes((long)copyBps)}/s";
                    });
                }
            });

            using var perStageCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var stageExitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _activeUploadingJobId = job.JobId;
            _activeJobCts = perStageCts;
            _activeJobExitTcs = stageExitTcs;

            string stagedFile;
            try
            {
                stagedFile = await StagingService.StageItemToPcAsync(linkedItem, Settings.StagingFolderPath, progress, perStageCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                continue;
            }
            finally
            {
                _activeJobCts = null;
                _activeUploadingJobId = null;
                _activeJobExitTcs = null;
                stageExitTcs.TrySetResult(true);
            }

            await Database.UpdateUploadJobStateByIdAsync(
                job.JobId,
                jobSize,
                0,
                existingMd5,
                job.ResumableSessionUri,
                FootageSyncStatus.Queued,
                null).ConfigureAwait(false);

            // Persist StagingPath in DB using a detached record
            await Database.UpsertUploadJobAsync(new UploadJobRecord
            {
                JobId = job.JobId,
                FileName = job.FileName,
                SourcePath = job.SourcePath,
                CompanionSrtPath = job.CompanionSrtPath,
                StagingPath = stagedFile,
                UseStaging = true,
                SizeBytes = jobSize,
                BytesSent = 0,
                Md5Checksum = existingMd5,
                TargetAccountId = job.TargetAccountId,
                TargetAccountEmail = job.TargetAccountEmail,
                SessionLabel = job.SessionLabel,
                CaptureTimeLocal = job.CaptureTimeLocal,
                Status = FootageSyncStatus.Queued
            }).ConfigureAwait(false);

            RunOnUi(() =>
            {
                linkedItem.StagingFilePath = stagedFile;
                job.StagingPath = stagedFile;
                job.Status = FootageSyncStatus.Queued;
                job.StageText = Loc["StageStagedReady"];
                RefreshStagingAndQueueMetrics();
            });
        }

        TrayService.ShowNotification(
            Loc["TrayQuickOffloadDoneTitle"],
            Loc.Format("TrayQuickOffloadDoneBodyFormat", stagingBatch.Count));
        RaiseToast(Loc["ToastQuickOffloadDone"]);
    }

    private async Task ExecuteSingleUploadJobAsync(
        UploadJobRecord nextJob,
        UploadExecutionInput execInput,
        GoogleAccountProfile targetAcc,
        CancellationToken ct)
    {
        var linkedItem = _masterCatalog.FirstOrDefault(i =>
            string.Equals(i.LocalFilePath, execInput.SourcePath, StringComparison.OrdinalIgnoreCase));

        int displayIndex = Math.Min(_sessionCompletedJobs + 1, Math.Max(1, _sessionTotalJobs));
        int displayTotal = Math.Max(displayIndex, _sessionTotalJobs);

        try
        {
            execInput = await EnsureJobMd5ComputedAsync(nextJob, execInput, linkedItem, displayIndex, displayTotal, ct).ConfigureAwait(false);

            RunOnUi(() =>
            {
                nextJob.Status = FootageSyncStatus.Uploading;
                nextJob.StageText = Loc["Stage2ConnectingDrive"];
                if (linkedItem is not null) linkedItem.SyncStatus = FootageSyncStatus.Uploading;
                UploadWidgetHeaderText = Loc.Format("UploadHeaderProgressFormat", displayIndex, displayTotal);
                CurrentUploadingFileName = execInput.FileName;
                CurrentUploadingPercentText = $"{nextJob.ProgressPercent:0.0}%";
                CurrentUploadingStageText = Loc["Stage2PreparingResumable"];
                CurrentUploadingBytesText = $"{UnifiedFootageItem.FormatBytes(nextJob.BytesSent)} / {UnifiedFootageItem.FormatBytes(execInput.SizeBytes)}";
                CurrentUploadingFileDetail = Loc.Format("TargetEmailFormat", execInput.TargetAccountEmail);
                CurrentUploadingFileProgress = nextJob.ProgressPercent;
                IsCurrentFileIndeterminate = true;
                RefreshStagingAndQueueMetrics();
            });

            var progressCallback = CreateCoalescedUploadProgressCallback(nextJob, execInput, linkedItem, displayIndex, displayTotal);

            bool isRclone = string.Equals(execInput.AuthProvider, "Rclone", StringComparison.OrdinalIgnoreCase);
            long bwLimitKbps = Settings.BandwidthLimitKbps;

            using var perJobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var jobExitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _activeUploadingJobId = execInput.JobId;
            _activeJobCts = perJobCts;
            _activeJobExitTcs = jobExitTcs;

            CloudFileRecord cloudRecord;
            try
            {
                cloudRecord = isRclone
                    ? await RcloneService.UploadJobViaRcloneAsync(
                        execInput,
                        bwLimitKbps,
                        progressCallback,
                        perJobCts.Token).ConfigureAwait(false)
                    : await DriveSyncService.UploadJobResumableAsync(
                        execInput,
                        () => Settings.BandwidthLimitKbps * 1024L,
                        progressCallback,
                        perJobCts.Token).ConfigureAwait(false);
            }
            finally
            {
                _activeJobCts = null;
                _activeUploadingJobId = null;
                _activeJobExitTcs = null;
                jobExitTcs.TrySetResult(true);
            }

            if (Settings.AutoCleanStaging)
            {
                StagingService.CleanStagedCopyAfterVerifiedUpload(nextJob, cloudRecord);
            }

            _sessionCompletedJobs++;
            _sessionCompletedBytes += cloudRecord.SizeBytes;

            HandleCompletedUploadOnUi(nextJob, execInput, targetAcc, linkedItem, cloudRecord);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Individual active job was cancelled by user via [X] — advance immediately to the next queued job!
        }
        catch (OperationCanceledException)
        {
            await Database.UpdateUploadJobStateByIdAsync(
                execInput.JobId,
                execInput.SizeBytes,
                nextJob.BytesSent,
                execInput.Md5Checksum,
                nextJob.ResumableSessionUri,
                FootageSyncStatus.Paused,
                null).ConfigureAwait(false);

            RunOnUi(() =>
            {
                nextJob.Status = FootageSyncStatus.Paused;
                nextJob.SpeedBytesPerSec = 0;
                nextJob.StageText = Loc["BadgePaused"];
            });
            throw;
        }
        catch (Exception ex)
        {
            await HandleFailedUploadAsync(nextJob, execInput, linkedItem, ex).ConfigureAwait(false);
        }
    }
}
