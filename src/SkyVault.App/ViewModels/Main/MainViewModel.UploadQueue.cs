using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.ViewModels;

public sealed partial class MainViewModel
{
    private readonly object _queueSync = new();
    private CancellationTokenSource _workerCts = new();
    private CancellationTokenSource? _activeJobCts;
    private TaskCompletionSource<bool>? _activeJobExitTcs;
    private string? _activeUploadingJobId;
    private bool _workerRunning;

    private int _sessionTotalJobs;
    private int _sessionCompletedJobs;
    private long _sessionCompletedBytes;
    private double _latestActiveSpeedBps;

    [ObservableProperty]
    private bool _isQueuePaused;

    [ObservableProperty]
    private string _activeSpeedText = "0 B/s";

    [ObservableProperty]
    private double _overallQueueProgress;

    [ObservableProperty]
    private string _overallQueueSummary = LocalizationService.Instance["NoActiveQueue"];

    [ObservableProperty]
    private string _etaText = "--";

    [ObservableProperty]
    private int _stagingClipCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveAccountTooltipText))]
    private string _stagingSummaryText = LocalizationService.Instance.FormatFileCountAndBytes(0, 0, "0 B");

    private void ApplyLoadedJobsOnUi(List<UploadJobRecord> jobs)
    {
        RunningAndQueuedJobs.Clear();
        CompletedJobs.Clear();
        FailedJobs.Clear();

        foreach (var job in jobs)
        {
            if (job.Status is FootageSyncStatus.SyncedBoth or FootageSyncStatus.CloudOnly)
                CompletedJobs.Add(job);
            else if (job.Status == FootageSyncStatus.Error)
                FailedJobs.Add(job);
            else
                RunningAndQueuedJobs.Add(job);
        }

        _sessionTotalJobs = RunningAndQueuedJobs.Count;
        _sessionCompletedJobs = 0;
        _sessionCompletedBytes = 0;
        RefreshStagingAndQueueMetrics();
    }

    public async Task EnqueueSyncAsync(IEnumerable<UnifiedFootageItem> items, bool quickOffloadToStaging)
    {
        if (ActiveTargetAccount is null)
        {
            RaiseToast(Loc["ToastConnectAccountFirst"]);
            App.MainAppWindow?.NavigateByTag("accounts");
            return;
        }

        var candidates = items
            .Where(i => !i.IsSyncedSafe && !string.IsNullOrWhiteSpace(i.LocalFilePath) && File.Exists(i.LocalFilePath))
            .ToList();

        if (candidates.Count == 0)
        {
            RaiseToast(Loc["ToastAllSelectedAlreadySynced"]);
            return;
        }

        var targetAcc = ActiveTargetAccount;
        string sessionLabel = SessionLabelInput?.Trim() ?? string.Empty;
        var existingPaths = RunningAndQueuedJobs.Select(j => j.SourcePath).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var newJobs = new List<(UnifiedFootageItem Item, UploadJobRecord Job)>();
        foreach (var item in candidates)
        {
            if (existingPaths.Contains(item.LocalFilePath!)) continue;

            // Remove stale failed entry for same source path if retrying via Timeline
            var staleFailed = FailedJobs.FirstOrDefault(f => string.Equals(f.SourcePath, item.LocalFilePath, StringComparison.OrdinalIgnoreCase));
            if (staleFailed is not null)
            {
                FailedJobs.Remove(staleFailed);
                _ = Task.Run(() => Database.DeleteUploadJobAsync(staleFailed.JobId));
            }

            var job = new UploadJobRecord
            {
                FileName = item.FileName,
                SourcePath = item.LocalFilePath!,
                CompanionSrtPath = item.LocalSrtPath,
                UseStaging = quickOffloadToStaging,
                SizeBytes = item.SizeBytes,
                Md5Checksum = item.Md5Checksum ?? string.Empty,
                TargetAccountId = targetAcc.AccountId,
                TargetAccountEmail = targetAcc.Email,
                SessionLabel = sessionLabel,
                CaptureTimeLocal = item.CaptureTimeLocal,
                Status = quickOffloadToStaging ? FootageSyncStatus.Staging : FootageSyncStatus.Queued,
                StageText = Loc["StageInQueue"]
            };
            newJobs.Add((item, job));
        }

        if (newJobs.Count == 0)
        {
            IsUploadWidgetVisible = true;
            IsUploadWidgetMinimized = false;
            return;
        }

        if (!_workerRunning)
        {
            _sessionTotalJobs = 0;
            _sessionCompletedJobs = 0;
            _sessionCompletedBytes = 0;
        }

        await Task.Run(() => Database.UpsertUploadJobsBatchAsync(newJobs.Select(x => x.Job))).ConfigureAwait(false);

        RunOnUi(() =>
        {
            foreach (var (item, job) in newJobs)
            {
                item.SyncStatus = job.Status;
                RunningAndQueuedJobs.Add(job);
            }

            _sessionTotalJobs += newJobs.Count;
            IsQueuePaused = false;
            IsUploadWidgetVisible = true;
            IsUploadWidgetMinimized = false;

            var firstJob = newJobs[0].Job;
            UploadWidgetHeaderText = Loc.Format("UploadPreparingHeaderFormat", RunningAndQueuedJobs.Count);
            CurrentUploadingFileName = firstJob.FileName;
            CurrentUploadingPercentText = "0%";
            CurrentUploadingStageText = Loc["Stage1PreparingSession"];
            CurrentUploadingBytesText = $"0 B / {UnifiedFootageItem.FormatBytes(firstJob.SizeBytes)}";
            CurrentUploadingElapsedText = Loc.Format("ElapsedFormat", "00:00");
            CurrentUploadingFileDetail = Loc.Format("TargetEmailFormat", targetAcc.Email);
            CurrentUploadingFileProgress = 0;
            IsCurrentFileIndeterminate = true;

            ClearSelection();
            RefreshTimelineGroupMetadataOnUi();
            RefreshStagingAndQueueMetrics();
            EnsureUploadWorkerRunning();
        });
    }

    public Task EnqueueAllPendingOnDriveAsync(string? driveRoot, bool quickOffload)
    {
        var pending = _masterCatalog.Where(i =>
            i.IsPendingUpload &&
            (string.IsNullOrWhiteSpace(driveRoot) ||
             (i.LocalFilePath?.StartsWith(driveRoot, StringComparison.OrdinalIgnoreCase) ?? false))).ToList();

        return EnqueueSyncAsync(pending, quickOffload);
    }

    public Task EnqueueSelectedAsync(bool quickOffload)
    {
        var selected = _masterCatalog.Where(i => i.IsSelected).ToList();
        return EnqueueSyncAsync(selected, quickOffload);
    }

    [RelayCommand]
    public async Task RetryAllFailedJobsAsync()
    {
        var failedList = FailedJobs.ToList();
        if (failedList.Count == 0) return;

        foreach (var job in failedList)
        {
            await RetryJobAsync(job);
        }
    }

    public async Task RetryJobAsync(UploadJobRecord job)
    {
        FailedJobs.Remove(job);
        job.Status = FootageSyncStatus.Queued;
        job.ErrorMessage = null;
        job.StageText = Loc["StageWaitingRetry"];
        job.SpeedBytesPerSec = 0;
        if (string.IsNullOrWhiteSpace(job.ResumableSessionUri))
        {
            job.BytesSent = 0;
        }

        if (!RunningAndQueuedJobs.Contains(job))
        {
            RunningAndQueuedJobs.Add(job);
            _sessionTotalJobs = Math.Max(_sessionTotalJobs + 1, RunningAndQueuedJobs.Count + _sessionCompletedJobs);
        }

        var linked = _masterCatalog.FirstOrDefault(i => string.Equals(i.LocalFilePath, job.SourcePath, StringComparison.OrdinalIgnoreCase));
        if (linked is not null)
        {
            linked.SyncStatus = FootageSyncStatus.Queued;
            linked.StatusMessage = null;
        }

        await Task.Run(() => Database.UpdateUploadJobStateByIdAsync(
            job.JobId,
            job.SizeBytes,
            job.BytesSent,
            job.Md5Checksum,
            job.ResumableSessionUri,
            FootageSyncStatus.Queued,
            null)).ConfigureAwait(false);

        RunOnUi(() =>
        {
            IsQueuePaused = false;
            IsUploadWidgetVisible = true;
            IsUploadWidgetMinimized = false;
            RefreshTimelineGroupMetadataOnUi();
            RefreshStagingAndQueueMetrics();
            EnsureUploadWorkerRunning();
        });
    }

    [RelayCommand]
    public void TogglePauseQueue()
    {
        IsQueuePaused = !IsQueuePaused;
        if (IsQueuePaused)
        {
            _workerCts.Cancel();
            foreach (var j in RunningAndQueuedJobs.Where(x => x.Status == FootageSyncStatus.Uploading))
            {
                j.Status = FootageSyncStatus.Paused;
                j.SpeedBytesPerSec = 0;
                j.StageText = Loc["StagePausedResumable"];
            }
            _latestActiveSpeedBps = 0;
            ActiveSpeedText = Loc["BadgePaused"];
            UploadWidgetHeaderText = Loc.Format("UploadPausedHeaderFormat", RunningAndQueuedJobs.Count);
            CurrentUploadingStageText = Loc["StagePausedByUser"];
            IsCurrentFileIndeterminate = false;
            TrayService.UpdateStatus(Loc["TraySyncPausedStatus"], true);
        }
        else
        {
            EnsureUploadWorkerRunning();
        }
        RefreshStagingAndQueueMetrics();
    }

    public async Task CancelJobAsync(UploadJobRecord job)
    {
        bool wasActiveUploading = string.Equals(_activeUploadingJobId, job.JobId, StringComparison.Ordinal);
        Task? activeExitWait = null;
        if (wasActiveUploading)
        {
            activeExitWait = _activeJobExitTcs?.Task;
            try { _activeJobCts?.Cancel(); } catch { }
        }

        if (activeExitWait is not null)
        {
            await Task.WhenAny(activeExitWait, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        }

        StagingCleanupResult stagingOutcome = await Task.Run(async () =>
        {
            // ZERO-DATA-LOSS GUARD: Protect Quick Offload staging files when cancelling an upload.
            var outcome = await StagingService.CleanStagedCopyOnCancelAsync(
                job,
                allowDeleteWhenSourceVerifiedIntact: false).ConfigureAwait(false);
            await Database.DeleteUploadJobAsync(job.JobId).ConfigureAwait(false);
            return outcome;
        }).ConfigureAwait(false);

        RunOnUi(() =>
        {
            RunningAndQueuedJobs.Remove(job);
            FailedJobs.Remove(job);
            var catalogItem = _masterCatalog.FirstOrDefault(i =>
                string.Equals(i.LocalFilePath, job.SourcePath, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(job.StagingPath) &&
                 string.Equals(i.StagingFilePath, job.StagingPath, StringComparison.OrdinalIgnoreCase)));
            if (catalogItem is not null && !catalogItem.IsSyncedSafe)
            {
                catalogItem.SyncStatus = FootageSyncStatus.LocalOnly;
                catalogItem.UploadProgressPercent = 0;
                if (!stagingOutcome.WasDeleted && !string.IsNullOrWhiteSpace(stagingOutcome.StagingPath))
                {
                    catalogItem.StagingFilePath = stagingOutcome.StagingPath;
                }
            }

            if (!stagingOutcome.WasDeleted && !string.IsNullOrWhiteSpace(stagingOutcome.StagingPath))
            {
                RaiseToast(Loc.Format(
                    "ToastCancelStagedPreservedFormat",
                    job.FileName,
                    Path.GetDirectoryName(stagingOutcome.StagingPath) ?? stagingOutcome.StagingPath));
            }

            RefreshTimelineGroupMetadataOnUi();
            RefreshStagingAndQueueMetrics();
        });
    }

    public void RefreshStagingAndQueueMetrics()
    {
        var staged = RunningAndQueuedJobs.Where(j => !string.IsNullOrWhiteSpace(j.StagingPath)).ToList();
        StagingClipCount = staged.Count;
        long stgBytes = staged.Sum(j => j.SizeBytes);
        StagingSummaryText = Loc.FormatFileCountAndBytes(StagingClipCount, stgBytes, UnifiedFootageItem.FormatBytes(stgBytes));

        long remainingTotalBytes = RunningAndQueuedJobs.Sum(j => j.SizeBytes);
        long activeSentBytes = RunningAndQueuedJobs.Sum(j => j.BytesSent);

        long grandTotalBytes = _sessionCompletedBytes + remainingTotalBytes;
        long grandSentBytes = _sessionCompletedBytes + activeSentBytes;

        if (RunningAndQueuedJobs.Count == 0)
        {
            if (_sessionCompletedJobs == 0)
            {
                OverallQueueProgress = 0;
                OverallQueueSummary = FailedJobs.Count > 0
                    ? Loc.Format("PendingFailedSummaryFormat", FailedJobs.Count)
                    : Loc["NoActiveQueue"];
            }
            else
            {
                OverallQueueProgress = 100;
                OverallQueueSummary = Loc.Format("QueueDoneSummaryFormat", UnifiedFootageItem.FormatBytes(_sessionCompletedBytes));
            }
            EtaText = FailedJobs.Count > 0 ? Loc["ActionNeeded"] : "--";
        }
        else
        {
            OverallQueueProgress = grandTotalBytes > 0 ? Math.Clamp((grandSentBytes * 100.0) / grandTotalBytes, 0.0, 100.0) : 0;
            OverallQueueSummary = $"{UnifiedFootageItem.FormatBytes(grandSentBytes)} / {UnifiedFootageItem.FormatBytes(grandTotalBytes)} ({OverallQueueProgress:0.0}%)";

            double activeSpd = Math.Max(RunningAndQueuedJobs.Max(j => j.SpeedBytesPerSec), _latestActiveSpeedBps);
            long bytesLeft = Math.Max(0, grandTotalBytes - grandSentBytes);
            if (IsQueuePaused)
            {
                EtaText = Loc["BadgePaused"];
            }
            else if (activeSpd > 1024 && bytesLeft > 0)
            {
                EtaText = FormatEtaText(bytesLeft / activeSpd);
            }
            else if (bytesLeft == 0)
            {
                EtaText = Loc["VerifyingMd5Short"];
            }
            else
            {
                EtaText = Loc["MeasuringSpeed"];
            }
        }
    }

    private string FormatEtaText(double seconds)
    {
        var eta = TimeSpan.FromSeconds(Math.Max(1, seconds));
        if (eta.TotalHours >= 1)
            return Loc.Format("EtaHoursMinutesFormat", (int)eta.TotalHours, eta.Minutes);
        if (eta.TotalMinutes >= 1)
            return Loc.Format("EtaMinutesSecondsFormat", (int)eta.TotalMinutes, eta.Seconds);
        return Loc.Format("EtaSecondsFormat", Math.Max(1, (int)Math.Ceiling(eta.TotalSeconds)));
    }

    private static string FormatDuration(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }
}
