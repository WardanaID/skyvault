using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using SkyVault.App.Services;
using SkyVault.Core.Data;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    public SkyVaultDatabase Database { get; }
    public StreamingHashService HashService { get; }
    public DroneMediaScanner Scanner { get; }
    public FootageComparisonEngine ComparisonEngine { get; }
    public SrtTelemetryParser SrtParser { get; }
    public ReverseGeocodingService GeocodingService { get; }
    public GoogleAuthService AuthService { get; }
    public GoogleDriveSyncService DriveSyncService { get; }
    public RcloneDriveService RcloneService { get; }
    public CloudStreamService CloudStreams { get; }
    public StagingAndCleanupService StagingService { get; }
    public FootageCopyService CopyService { get; }
    public ThumbnailExtractorService ThumbnailService { get; }
    public HoverPreviewService HoverPreview { get; }
    public AppUpdateService UpdateService { get; }
    public SystemTrayService TrayService { get; }
    public LocalizationService Loc => LocalizationService.Instance;

    private readonly DispatcherQueue _dispatcher;
    private List<UnifiedFootageItem> _masterCatalog = [];

    public ObservableCollection<DateTimelineGroup> TimelineGroups { get; } = [];
    public ObservableCollection<DateTimelineGroup> FavoritesGroups { get; } = [];
    public ObservableCollection<TagSummaryItem> CatalogTags { get; } = [];
    public ObservableCollection<RemovableDriveSummary> RemovableDrives { get; } = [];
    public ObservableCollection<WatchedFolderRecord> WatchedFolders { get; } = [];
    public ObservableCollection<GoogleAccountProfile> Accounts { get; } = [];
    public ObservableCollection<UploadJobRecord> RunningAndQueuedJobs { get; } = [];
    public ObservableCollection<UploadJobRecord> CompletedJobs { get; } = [];
    public ObservableCollection<UploadJobRecord> FailedJobs { get; } = [];

    [ObservableProperty]
    private AppSettingsModel _settings = new();

    public event EventHandler<string>? ToastMessageRaised;
    public event EventHandler? CatalogUpdated;
    public event EventHandler? LabelsUpdated;

    public MainViewModel(DispatcherQueue dispatcher, SystemTrayService trayService)
    {
        _dispatcher = dispatcher;
        TrayService = trayService;

        Database = new SkyVaultDatabase();
        RunningAndQueuedJobs.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(QueueBadgeVisibility));
            OnPropertyChanged(nameof(QueueBadgeOpacity));
        };
        FailedJobs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(RetryFailedJobsVisibility));
        Loc.PropertyChanged += (_, _) => OnLocalizationChanged();

        HashService = new StreamingHashService(Database);
        Scanner = new DroneMediaScanner();
        ComparisonEngine = new FootageComparisonEngine();
        SrtParser = new SrtTelemetryParser();
        GeocodingService = new ReverseGeocodingService(Database);
        AuthService = new GoogleAuthService(Database);
        DriveSyncService = new GoogleDriveSyncService(Database, AuthService);
        RcloneService = new RcloneDriveService(Database);
        CloudStreams = new CloudStreamService(AuthService, RcloneService);
        StagingService = new StagingAndCleanupService(Database);
        CopyService = new FootageCopyService(CloudStreams);
        ThumbnailService = new ThumbnailExtractorService();
        HoverPreview = new HoverPreviewService();
        UpdateService = new AppUpdateService();
    }

    private void OnLocalizationChanged()
    {
        RunOnUi(() =>
        {
            foreach (var acc in Accounts) acc.NotifyLocalizationChanged();
            foreach (var drv in RemovableDrives) drv.NotifyLocalizationChanged();
            foreach (var wf in WatchedFolders) wf.NotifyLocalizationChanged();

            OnPropertyChanged(nameof(ActiveAccountPillText));
            OnPropertyChanged(nameof(ActiveAccountDisplayEmail));
            OnPropertyChanged(nameof(ActiveAccountQuotaDisplay));
            OnPropertyChanged(nameof(ActiveAccountTooltipText));

            UpdatePillText = LatestUpdateInfo is { IsUpdateAvailable: true } info
                ? Loc.Format("UpdateVersionPillFormat", info.LatestVersion)
                : Loc["UpdateAvailablePill"];

            if (_activePostUpdateNotification is { } postUpdate)
            {
                ApplyPostUpdateCardTexts(postUpdate);
            }

            if (!_workerRunning)
            {
                if (IsQueuePaused)
                {
                    ActiveSpeedText = Loc["BadgePaused"];
                    UploadWidgetHeaderText = Loc.Format("UploadPausedHeaderFormat", RunningAndQueuedJobs.Count);
                    CurrentUploadingStageText = Loc["StagePausedByUser"];
                    TrayService.UpdateStatus(Loc["TraySyncPausedStatus"], true);
                }
                else if (RunningAndQueuedJobs.Count == 0 && _sessionCompletedJobs > 0 && FailedJobs.Count == 0)
                {
                    ActiveSpeedText = Loc["StatusDone"];
                    UploadWidgetHeaderText = Loc.Format("UploadAllFinishedHeaderFormat", _sessionCompletedJobs);
                    CurrentUploadingFileName = Loc["UploadAllMd5Matched"];
                    CurrentUploadingStageText = Loc["UploadSavedSafeInDrive"];
                    CurrentUploadingElapsedText = Loc["StatusVerified"];
                    TrayService.UpdateStatus(Loc["TraySyncAllDoneStatus"], false);
                }
                else if (RunningAndQueuedJobs.Count == 0 && FailedJobs.Count == 0)
                {
                    ActiveSpeedText = "0 B/s";
                    UploadWidgetHeaderText = Loc["UploadWidgetDefaultHeader"];
                    CurrentUploadingStageText = Loc["UploadWidgetWaiting"];
                }
            }

            if (!IsCopyRunning && !CanOpenCopyDestination)
            {
                CopyWidgetHeaderText = Loc["CopyWidgetDefaultHeader"];
                CurrentCopyingStageText = Loc["CopyWidgetPreparing"];
            }

            RefreshStagingAndQueueMetrics();
            RebuildFilteredGroupsOnUi();
        });
    }

    public bool HasActiveTransfers => IsCopyRunning || RunningAndQueuedJobs.Any(j =>
        j.Status is FootageSyncStatus.Staging or FootageSyncStatus.Queued or FootageSyncStatus.Uploading);

    public IReadOnlyList<UnifiedFootageItem> GetMasterCatalogSnapshot() => _masterCatalog;

    public Task InitializeInBackgroundAsync()
    {
        return Task.Run(async () =>
        {
            await Database.InitializeAsync().ConfigureAwait(false);
            await Database.RebindOrphanJobsToActiveAccountsAsync().ConfigureAwait(false);
            var loadedSettings = await Database.LoadSettingsAsync().ConfigureAwait(false);
            var accounts = await Database.GetAccountsAsync().ConfigureAwait(false);
            var jobs = await Database.GetUploadJobsAsync().ConfigureAwait(false);

            // Cleanly recover any interrupted Uploading jobs from a previous session before binding to XAML!
            var recoveredJobs = new List<UploadJobRecord>();
            foreach (var j in jobs)
            {
                if (j.Status == FootageSyncStatus.Uploading)
                {
                    j.Status = FootageSyncStatus.Queued;
                    if (string.IsNullOrWhiteSpace(j.ResumableSessionUri))
                    {
                        j.BytesSent = 0;
                    }
                    j.ErrorMessage = null;
                    recoveredJobs.Add(j);
                }
            }
            if (recoveredJobs.Count > 0)
            {
                await Database.UpsertUploadJobsBatchAsync(recoveredJobs).ConfigureAwait(false);
            }

            // Seed diagnostic log with any persisted failed jobs from previous sessions so user can always copy them
            foreach (var failed in jobs.Where(j => j.Status == FootageSyncStatus.Error && !string.IsNullOrWhiteSpace(j.ErrorMessage)))
            {
                AppDiagnosticsLogger.LogError(
                    "Upload (Riwayat Sebelumnya)",
                    failed.ErrorMessage!,
                    failed.FileName,
                    $"SourcePath={failed.SourcePath}\nTargetAccount={failed.TargetAccountEmail}\nBytesSent={failed.BytesSent}/{failed.SizeBytes}");
            }

            bool hasPendingOnStart = false;

            RunOnUi(() =>
            {
                Settings = loadedSettings;
                Loc.LanguageCode = loadedSettings.LanguageCode;
                SessionLabelInput = loadedSettings.DefaultSessionLabel;

                Accounts.Clear();
                foreach (var acc in accounts) Accounts.Add(acc);
                ActiveTargetAccount = Accounts.FirstOrDefault(a => a.IsActiveUploadTarget) ?? Accounts.FirstOrDefault();

                ApplyLoadedJobsOnUi(jobs);
                hasPendingOnStart = RunningAndQueuedJobs.Count > 0;
                App.MainAppWindow?.ApplyThemeSetting(loadedSettings.ThemeMode);
                ApplyLoadedDisplayScalingOnUi(loadedSettings);
            });

            // Heal fallback account email/quota in background without blocking scan
            _ = Task.Run(() => HealAccountsMetadataInBackgroundAsync(accounts));

            // Check whether SkyVault just started after a successful update and persist LastSeenAppVersion
            _ = Task.Run(() => CheckPostUpdateChangelogOnStartupAsync(loadedSettings));

            if (loadedSettings.AutoCheckUpdates)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(2500).ConfigureAwait(false);
                    await CheckForAppUpdatesAsync(isManualUserCheck: false).ConfigureAwait(false);
                });
            }

            await ScanAllSourcesAndRebuildTimelineAsync().ConfigureAwait(false);

            if (hasPendingOnStart && !IsQueuePaused)
            {
                RunOnUi(() =>
                {
                    IsUploadWidgetVisible = true;
                    IsUploadWidgetMinimized = false;
                });
                EnsureUploadWorkerRunning();
            }
        });
    }

    public void StopAllTransfersForExit()
    {
        IsQueuePaused = true;
        try { _workerCts.Cancel(); } catch { }
        try { _copyCts?.Cancel(); } catch { }
        try { _localThumbWorkersCts?.Cancel(); } catch { }
    }

    public void RaiseToast(string message)
    {
        RunOnUi(() => ToastMessageRaised?.Invoke(this, message));
    }

    public void CopyJobErrorToClipboard(UploadJobRecord job)
    {
        string report = AppDiagnosticsLogger.BuildCopyableReport(errorsAndRetriesOnly: false, filterFileName: job.FileName);
        if (!string.IsNullOrWhiteSpace(job.FullErrorDetails) && !report.Contains(job.FullErrorDetails, StringComparison.Ordinal))
        {
            report += $"\n\n--- Job Raw Detail ({job.FileName}) ---\n{job.FullErrorDetails}";
        }
        else if (!string.IsNullOrWhiteSpace(job.ErrorMessage) &&
                 (report.Contains("(Belum ada catatan", StringComparison.Ordinal) || report.Contains("(No error or retry", StringComparison.Ordinal)))
        {
            report = $"=== SKYVAULT JOB ERROR ===\nFile: {job.FileName}\nAccount: {job.TargetAccountEmail}\nProgress: {job.BytesSent}/{job.SizeBytes}\nError: {job.ErrorMessage}";
        }

        var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
        pkg.SetText(report);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
        Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
        RaiseToast(Loc.Format("ToastJobErrorCopiedFormat", job.FileName));
    }

    public void CopyAllDiagnosticsToClipboard(bool errorsAndRetriesOnly = true)
    {
        string report = AppDiagnosticsLogger.BuildCopyableReport(errorsAndRetriesOnly);
        var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
        pkg.SetText(report);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
        Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
        RaiseToast(Loc["ToastDiagCopied"]);
    }

    public void RunOnUi(Action action)
    {
        if (_dispatcher.HasThreadAccess)
        {
            action();
        }
        else
        {
            _dispatcher.TryEnqueue(() => action());
        }
    }
}
