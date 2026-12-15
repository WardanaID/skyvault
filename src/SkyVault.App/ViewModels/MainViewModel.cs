using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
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
    private readonly object _queueSync = new();
    private CancellationTokenSource? _activeScanCts;
    private CancellationTokenSource _workerCts = new();
    private CancellationTokenSource? _activeJobCts;
    private TaskCompletionSource<bool>? _activeJobExitTcs;
    private string? _activeUploadingJobId;
    private bool _workerRunning;
    private CancellationTokenSource? _copyCts;
    private List<UnifiedFootageItem> _masterCatalog = [];
    private readonly SemaphoreSlim _labelSaveLock = new(1, 1);
    private readonly SemaphoreSlim _cloudLabelSyncLock = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cloudLabelPushDebounce = new(StringComparer.Ordinal);
    private List<TagSummaryItem> _persistedTagSummaries = [];
    private bool _suppressFavoritesRebuild;
    private readonly ConcurrentDictionary<string, DroneTrajectorySummary> _flightTrajectoryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<DroneTrajectorySummary>> _inflightTrajectoryLoads = new(StringComparer.OrdinalIgnoreCase);

    private int _sessionTotalJobs;
    private int _sessionCompletedJobs;
    private long _sessionCompletedBytes;
    private double _latestActiveSpeedBps;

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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveAccountQuotaBarVisibility))]
    [NotifyPropertyChangedFor(nameof(ActiveAccountCompactInitials))]
    [NotifyPropertyChangedFor(nameof(ActiveAccountPillText))]
    [NotifyPropertyChangedFor(nameof(ActiveAccountDisplayEmail))]
    [NotifyPropertyChangedFor(nameof(ActiveAccountQuotaDisplay))]
    [NotifyPropertyChangedFor(nameof(ActiveAccountTooltipText))]
    private GoogleAccountProfile? _activeTargetAccount;

    private System.ComponentModel.PropertyChangedEventHandler? _activeAccountPropHandler;

    public Visibility ActiveAccountQuotaBarVisibility =>
        ActiveTargetAccount is { HasQuotaLimit: true } ? Visibility.Visible : Visibility.Collapsed;

    public string ActiveAccountCompactInitials =>
        ActiveTargetAccount?.Initials ?? "G";

    public string ActiveAccountPillText =>
        ActiveTargetAccount is { Email.Length: > 0 } acc ? acc.Email : Loc["NoDriveAccountShort"];

    public string ActiveAccountDisplayEmail =>
        ActiveTargetAccount is { Email.Length: > 0 } acc ? acc.Email : Loc["ConnectGoogleDrive"];

    public string ActiveAccountQuotaDisplay =>
        ActiveTargetAccount is { } acc ? acc.FormattedQuotaSummary : Loc.Format("QuotaUsedOnly", "0 B");

    public string ActiveAccountTooltipText =>
        ActiveTargetAccount is { } acc
            ? $"{Loc.ActiveUploadTarget}: {acc.Email}\n{acc.FormattedQuotaSummary}\n{Loc["StagingBuffer"]}: {StagingSummaryText}"
            : $"{Loc.ActiveUploadTarget}: {Loc["ConnectGoogleDrive"]}\n{Loc["StagingBuffer"]}: {StagingSummaryText}";

    [ObservableProperty]
    private RemovableDriveSummary? _primarySdCard;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SdBadgeVisibility))]
    [NotifyPropertyChangedFor(nameof(SdBadgeOpacity))]
    private bool _hasDetectedSdCard;

    public Visibility SdBadgeVisibility => HasDetectedSdCard ? Visibility.Visible : Visibility.Collapsed;
    public double SdBadgeOpacity => HasDetectedSdCard ? 1.0 : 0.0;
    public Visibility QueueBadgeVisibility => RunningAndQueuedJobs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public double QueueBadgeOpacity => RunningAndQueuedJobs.Count > 0 ? 1.0 : 0.0;
    public Visibility RetryFailedJobsVisibility => FailedJobs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    private TimelineFilterMode _statusFilter = TimelineFilterMode.All;

    [ObservableProperty]
    private MediaFilterMode _mediaFilter = MediaFilterMode.AllMedia;

    [ObservableProperty]
    private string? _accountFilterId;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private double _cardWidth = 264;

    [ObservableProperty]
    private double _timelineCardHeight = UiScalingPolicy.ComputeTimelineCardHeight(UiScalingPolicy.DefaultTextScalePercent);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UiScaleDisplayText))]
    [NotifyPropertyChangedFor(nameof(CanDecreaseUiScale))]
    [NotifyPropertyChangedFor(nameof(CanIncreaseUiScale))]
    [NotifyPropertyChangedFor(nameof(IsDisplayScalingCustom))]
    private int _uiScalePercent = UiScalingPolicy.DefaultUiScalePercent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextScaleDisplayText))]
    [NotifyPropertyChangedFor(nameof(CanDecreaseTextScale))]
    [NotifyPropertyChangedFor(nameof(CanIncreaseTextScale))]
    [NotifyPropertyChangedFor(nameof(IsDisplayScalingCustom))]
    private int _textScalePercent = UiScalingPolicy.DefaultTextScalePercent;

    public string UiScaleDisplayText => $"{UiScalePercent}%";
    public string TextScaleDisplayText => $"{TextScalePercent}%";
    public bool CanDecreaseUiScale => UiScalingPolicy.CanDecreaseUiScale(UiScalePercent);
    public bool CanIncreaseUiScale => UiScalingPolicy.CanIncreaseUiScale(UiScalePercent);
    public bool CanDecreaseTextScale => UiScalingPolicy.CanDecreaseTextScale(TextScalePercent);
    public bool CanIncreaseTextScale => UiScalingPolicy.CanIncreaseTextScale(TextScalePercent);
    public bool IsDisplayScalingCustom =>
        UiScalePercent != UiScalingPolicy.DefaultUiScalePercent ||
        TextScalePercent != UiScalingPolicy.DefaultTextScalePercent;

    [ObservableProperty]
    private string _sessionLabelInput = string.Empty;

    [ObservableProperty]
    private int _allCount;

    [ObservableProperty]
    private int _pendingCount;

    [ObservableProperty]
    private int _syncedCount;

    [ObservableProperty]
    private int _onSdCount;

    [ObservableProperty]
    private bool _isEmptyTimeline = true;

    [ObservableProperty]
    private FavoritesFilterMode _favoritesFilter = FavoritesFilterMode.AllLabeled;

    [ObservableProperty]
    private MediaFilterMode _favoritesMediaFilter = MediaFilterMode.AllMedia;

    [ObservableProperty]
    private string? _selectedTagFilter;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAnyLabeledFootage))]
    [NotifyPropertyChangedFor(nameof(FavoritesEmptyLibraryVisibility))]
    [NotifyPropertyChangedFor(nameof(FavoritesEmptyFilteredVisibility))]
    private int _labeledFootageCount;

    [ObservableProperty]
    private int _favoritesOnlyCount;

    [ObservableProperty]
    private int _taggedOnlyCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCatalogTags))]
    private int _distinctTagCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FavoritesListVisibility))]
    [NotifyPropertyChangedFor(nameof(FavoritesEmptyLibraryVisibility))]
    [NotifyPropertyChangedFor(nameof(FavoritesEmptyFilteredVisibility))]
    private bool _isEmptyFavoritesView = true;

    [ObservableProperty]
    private string _favoritesStatsSummaryText = string.Empty;

    public bool HasAnyLabeledFootage => LabeledFootageCount > 0;
    public bool HasCatalogTags => DistinctTagCount > 0;
    public Visibility FavoritesListVisibility => !IsEmptyFavoritesView ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FavoritesEmptyLibraryVisibility => (IsEmptyFavoritesView && LabeledFootageCount == 0) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FavoritesEmptyFilteredVisibility => (IsEmptyFavoritesView && LabeledFootageCount > 0) ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    private int _selectedCount;

    [ObservableProperty]
    private string _selectedSummaryText = string.Empty;

    [ObservableProperty]
    private bool _hasSelection;

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private bool _isIndexingFlightCoordinates;

    [ObservableProperty]
    private string _statusBannerText = string.Empty;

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

    // Floating Always-On-Top Bottom-Right Upload Progress Card state
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpandedUploadCardVisibility))]
    [NotifyPropertyChangedFor(nameof(MinimizedUploadPillVisibility))]
    private bool _isUploadWidgetVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpandedUploadCardVisibility))]
    [NotifyPropertyChangedFor(nameof(MinimizedUploadPillVisibility))]
    private bool _isUploadWidgetMinimized;

    public Visibility ExpandedUploadCardVisibility =>
        (IsUploadWidgetVisible && !IsUploadWidgetMinimized) ? Visibility.Visible : Visibility.Collapsed;

    public Visibility MinimizedUploadPillVisibility =>
        (IsUploadWidgetVisible && IsUploadWidgetMinimized) ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    private string _uploadWidgetHeaderText = LocalizationService.Instance["UploadWidgetDefaultHeader"];

    [ObservableProperty]
    private string _currentUploadingFileName = "--";

    [ObservableProperty]
    private string _currentUploadingPercentText = "0%";

    [ObservableProperty]
    private string _currentUploadingStageText = LocalizationService.Instance["UploadWidgetWaiting"];

    [ObservableProperty]
    private string _currentUploadingBytesText = "0 B / 0 B";

    [ObservableProperty]
    private string _currentUploadingElapsedText = "00:00";

    [ObservableProperty]
    private string _currentUploadingFileDetail = string.Empty;

    [ObservableProperty]
    private double _currentUploadingFileProgress;

    [ObservableProperty]
    private bool _isCurrentFileIndeterminate;

    // Floating Bottom-Right "Salin ke" (Local Copy / Cloud Download + Copy) Progress Card state
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyWidgetVisibility))]
    private bool _isCopyWidgetVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyCancelVisibility))]
    [NotifyPropertyChangedFor(nameof(CopyDismissVisibility))]
    [NotifyPropertyChangedFor(nameof(CopyOpenFolderVisibility))]
    private bool _isCopyRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyOpenFolderVisibility))]
    private string _lastCopyDestinationFolder = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyOpenFolderVisibility))]
    private bool _canOpenCopyDestination;

    private string? _lastCopiedHighlightFilePath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyBatchProgressVisibility))]
    private bool _hasMultipleCopyItems;

    public Visibility CopyWidgetVisibility => IsCopyWidgetVisible ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CopyCancelVisibility => IsCopyRunning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CopyDismissVisibility => !IsCopyRunning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CopyOpenFolderVisibility =>
        (!IsCopyRunning && CanOpenCopyDestination && !string.IsNullOrWhiteSpace(LastCopyDestinationFolder))
            ? Visibility.Visible
            : Visibility.Collapsed;
    public Visibility CopyBatchProgressVisibility => HasMultipleCopyItems ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    private string _copyWidgetHeaderText = LocalizationService.Instance["CopyWidgetDefaultHeader"];

    [ObservableProperty]
    private string _copySpeedText = "--";

    [ObservableProperty]
    private string _currentCopyingFileName = "--";

    [ObservableProperty]
    private string _currentCopyingPercentText = "0%";

    [ObservableProperty]
    private string _currentCopyingStageText = LocalizationService.Instance["CopyWidgetPreparing"];

    [ObservableProperty]
    private string _currentCopyingBytesText = "0 B / 0 B";

    [ObservableProperty]
    private string _currentCopyingDestText = string.Empty;

    [ObservableProperty]
    private double _currentCopyingFileProgress;

    [ObservableProperty]
    private bool _isCurrentCopyIndeterminate;

    [ObservableProperty]
    private double _overallCopyProgress;

    [ObservableProperty]
    private string _overallCopySummary = string.Empty;

    // Seamless In-App Auto-Update state
    public string CurrentAppVersionDisplay => $"SkyVault v{AppUpdateService.GetCurrentVersionString()} (Windows x64)";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateAvailableVisibility))]
    private bool _isUpdateAvailable;

    public Visibility UpdateAvailableVisibility => IsUpdateAvailable ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    private string _updatePillText = LocalizationService.Instance["UpdateAvailablePill"];

    public AppUpdateCheckResult? LatestUpdateInfo { get; private set; }

    // Bottom-right Post-Update Changelog Card state (positioned in BottomRightHudStack like upload card)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PostUpdateChangelogVisibility))]
    private bool _isPostUpdateChangelogVisible;

    public Visibility PostUpdateChangelogVisibility =>
        IsPostUpdateChangelogVisible ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    private string _postUpdateChangelogHeaderText = string.Empty;

    [ObservableProperty]
    private string _postUpdateChangelogSubtitleText = string.Empty;

    [ObservableProperty]
    private string _postUpdateVersionBadgeText = string.Empty;

    [ObservableProperty]
    private string _postUpdateChangelogMarkdown = string.Empty;

    private PostUpdateChangelogNotification? _activePostUpdateNotification;
    private IReadOnlyList<AppReleaseChangelogEntry> _releaseChangelogs = [];

    public IReadOnlyList<AppReleaseChangelogEntry> ReleaseChangelogs => _releaseChangelogs;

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
        Loc.PropertyChanged += (_, _) =>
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
        };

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

    public bool HasActiveTransfers => IsCopyRunning || RunningAndQueuedJobs.Any(j =>
        j.Status is FootageSyncStatus.Staging or FootageSyncStatus.Queued or FootageSyncStatus.Uploading);

    public List<UnifiedFootageItem> GetVisibleFlatItems()
    {
        return TimelineGroups.SelectMany(g => g.Items).ToList();
    }

    public List<UnifiedFootageItem> GetVisibleFavoritesFlatItems()
    {
        return FavoritesGroups.SelectMany(g => g.Items).ToList();
    }

    public List<TagSummaryItem> GetTagSuggestionsForItem(UnifiedFootageItem? item, string? query)
    {
        var combined = new List<TagSummaryItem>(CatalogTags.Count + _persistedTagSummaries.Count);
        combined.AddRange(CatalogTags);
        combined.AddRange(_persistedTagSummaries);
        return FootageLabelEngine.BuildTagSuggestions(query, combined, item?.Tags ?? []);
    }

    public List<string> GetAllKnownTagNames()
    {
        var names = new List<string>(CatalogTags.Count + _persistedTagSummaries.Count);
        foreach (var t in CatalogTags) names.Add(t.Name);
        foreach (var t in _persistedTagSummaries) names.Add(t.Name);
        return names;
    }

    public bool ToggleFavorite(UnifiedFootageItem item)
    {
        if (item is null) return false;
        item.IsFavorite = !item.IsFavorite;
        PersistItemLabelsAndRefreshUi(item);
        return item.IsFavorite;
    }

    public List<string> AddTagsToItem(UnifiedFootageItem item, string rawInput)
    {
        if (item is null || string.IsNullOrWhiteSpace(rawInput)) return [];

        var resolved = FootageLabelEngine.ParseAndResolveTags(rawInput, GetAllKnownTagNames());
        var added = new List<string>();

        foreach (var tag in resolved)
        {
            if (!item.HasTag(tag))
            {
                item.Tags.Add(tag);
                added.Add(tag);
            }
        }

        if (added.Count > 0)
        {
            PersistItemLabelsAndRefreshUi(item);
        }

        return added;
    }

    public bool RemoveTagFromItem(UnifiedFootageItem item, string tagName)
    {
        if (item is null || string.IsNullOrWhiteSpace(tagName)) return false;

        string? existing = item.Tags.FirstOrDefault(t => string.Equals(t, tagName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (existing is null) return false;

        item.Tags.Remove(existing);
        PersistItemLabelsAndRefreshUi(item);
        return true;
    }

    private void PersistItemLabelsAndRefreshUi(UnifiedFootageItem item)
    {
        RebuildFavoritesGroupsOnUi();
        LabelsUpdated?.Invoke(this, EventArgs.Empty);

        var keysSnapshot = FootageLabelEngine.BuildIdentityKeys(item, includeFallbackSignature: true);
        bool isFavSnapshot = item.IsFavorite;
        var tagsSnapshot = item.Tags.ToList();
        DateTime editedUtc = DateTime.UtcNow;
        string? cloudFileId = CloudStreamService.IsRealGoogleDriveFileId(item.CloudFileId)
            ? item.CloudFileId
            : null;
        GoogleAccountProfile? targetAcc = cloudFileId is not null ? ResolveCloudAccountForItem(item) : null;
        string fileName = item.FileName;

        _ = Task.Run(async () =>
        {
            string? savedItemId = null;
            await _labelSaveLock.WaitAsync().ConfigureAwait(false);
            try
            {
                savedItemId = await Database.SaveFootageLabelStateAsync(
                    keysSnapshot,
                    isFavSnapshot,
                    tagsSnapshot,
                    updatedUtc: editedUtc,
                    markPendingCloudSync: true).ConfigureAwait(false);
                var refreshedPersisted = await Database.LoadAllPersistedTagSummariesAsync().ConfigureAwait(false);
                RunOnUi(() => _persistedTagSummaries = refreshedPersisted);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.LogWarning("Labels", $"Gagal menyimpan favorit/tag: {ex.Message}", fileName);
            }
            finally
            {
                _labelSaveLock.Release();
            }

            if (cloudFileId is not null && targetAcc is not null && !string.IsNullOrWhiteSpace(savedItemId))
            {
                ScheduleDebouncedCloudLabelPush(targetAcc, cloudFileId);
            }
        });
    }

    private void ScheduleDebouncedCloudLabelPush(GoogleAccountProfile account, string driveFileId)
    {
        if (!CloudStreamService.IsRealGoogleDriveFileId(driveFileId)) return;

        var cts = new CancellationTokenSource();
        var previous = _cloudLabelPushDebounce.AddOrUpdate(driveFileId, cts, (_, old) =>
        {
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
            return cts;
        });
        _ = previous;
        var token = cts.Token;
        string accountId = account.AccountId;
        bool isRclone = account.IsRcloneProvider;

        _ = Task.Run(async () =>
        {
            try
            {
                // Coalesce rapid consecutive tag/favorite clicks on the same clip into one clean Drive PATCH
                await Task.Delay(350, token).ConfigureAwait(false);

                var pendingForAccount = await Database.GetPendingCloudLabelPushesAsync(accountId).ConfigureAwait(false);
                var targetPush = pendingForAccount.FirstOrDefault(p =>
                    string.Equals(p.DriveFileId, driveFileId, StringComparison.Ordinal));
                if (targetPush is null || token.IsCancellationRequested)
                {
                    return;
                }

                var (ok, writtenChunks) = isRclone
                    ? await RcloneService.UpdateFileLabelPropertiesAsync(
                        accountId,
                        targetPush.DriveFileId,
                        targetPush.IsFavorite,
                        targetPush.Tags,
                        targetPush.UpdatedUtc,
                        targetPush.PreviousCloudTagChunks,
                        targetPush.FileName,
                        token).ConfigureAwait(false)
                    : await DriveSyncService.UpdateFileLabelPropertiesAsync(
                        accountId,
                        targetPush.DriveFileId,
                        targetPush.IsFavorite,
                        targetPush.Tags,
                        targetPush.UpdatedUtc,
                        targetPush.PreviousCloudTagChunks,
                        targetPush.FileName,
                        token).ConfigureAwait(false);

                if (ok)
                {
                    await Database.MarkFootageLabelCloudSyncedAsync(
                        targetPush.ItemId,
                        targetPush.UpdatedUtc,
                        writtenChunks).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.LogWarning("Labels", $"Sinkronisasi cloud favorit/tag tertunda: {ex.Message}", driveFileId);
            }
            finally
            {
                if (_cloudLabelPushDebounce.TryGetValue(driveFileId, out var active) && ReferenceEquals(active, cts))
                {
                    _cloudLabelPushDebounce.TryRemove(driveFileId, out _);
                }
                cts.Dispose();
            }
        }, CancellationToken.None);
    }

    public async Task SyncAllAccountsCloudLabelsInBackgroundAsync(CancellationToken ct = default)
    {
        if (!await _cloudLabelSyncLock.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var accountsSnapshot = await Database.GetAccountsAsync().ConfigureAwait(false);
            if (accountsSnapshot.Count == 0) return;

            bool anyLocalChange = false;
            foreach (var acc in accountsSnapshot)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    bool changed = acc.IsRcloneProvider
                        ? await RcloneService.SyncAccountCloudLabelsAsync(acc, ct).ConfigureAwait(false)
                        : await DriveSyncService.SyncAccountCloudLabelsAsync(acc, ct).ConfigureAwait(false);
                    if (changed)
                    {
                        anyLocalChange = true;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    AppDiagnosticsLogger.LogWarning("Labels", $"Gagal sinkron label cloud untuk {acc.Email}: {ex.Message}");
                }
            }

            if (anyLocalChange && !ct.IsCancellationRequested)
            {
                var refreshedLabels = await Database.LoadAllFootageLabelsAsync(includeTombstones: true).ConfigureAwait(false);
                var refreshedPersistedTags = await Database.LoadAllPersistedTagSummariesAsync().ConfigureAwait(false);

                RunOnUi(() =>
                {
                    var newlyLinked = FootageLabelEngine.HydrateCatalogLabels(
                        _masterCatalog,
                        refreshedLabels,
                        resetUnmatchedItems: true);
                    _persistedTagSummaries = refreshedPersistedTags;
                    RebuildFavoritesGroupsOnUi();
                    LabelsUpdated?.Invoke(this, EventArgs.Empty);

                    if (newlyLinked.Count > 0)
                    {
                        _ = Task.Run(() => Database.LinkFootageLabelKeysBatchAsync(newlyLinked));
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _cloudLabelSyncLock.Release();
        }
    }

    public IReadOnlyList<UnifiedFootageItem> GetMasterCatalogSnapshot() => _masterCatalog;

    public GoogleAccountProfile? ResolveCloudAccountForItem(UnifiedFootageItem item)
    {
        return Accounts.FirstOrDefault(a => a.AccountId == item.CloudAccountId)
               ?? Accounts.FirstOrDefault(a => string.Equals(a.Email, item.CloudAccountEmail, StringComparison.OrdinalIgnoreCase))
               ?? ActiveTargetAccount
               ?? Accounts.FirstOrDefault();
    }

    private static string BuildTrajectoryCacheKey(UnifiedFootageItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.LocalSrtPath))
        {
            return $"LOCALSRT::{item.LocalSrtPath}";
        }
        if (!string.IsNullOrWhiteSpace(item.CloudFileId))
        {
            return $"CLOUDSRT::{item.CloudFileId}";
        }
        return $"ITEM::{item.UniqueKey}";
    }

    public DroneTrajectorySummary? TryGetCachedFlightTrajectory(UnifiedFootageItem item)
    {
        if (item is null) return null;
        string key = BuildTrajectoryCacheKey(item);
        return _flightTrajectoryCache.TryGetValue(key, out var cached) ? cached : null;
    }

    public async Task<DroneTrajectorySummary> GetOrLoadFlightTrajectoryAsync(
        UnifiedFootageItem item,
        CancellationToken ct = default)
    {
        if (item is null || !item.HasSrt)
        {
            return DroneTrajectorySummary.Empty;
        }

        string cacheKey = BuildTrajectoryCacheKey(item);
        if (_flightTrajectoryCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var sharedTask = _inflightTrajectoryLoads.GetOrAdd(
            cacheKey,
            _ => LoadAndSimplifyFlightTrajectoryCoreAsync(item, cacheKey));

        try
        {
            return await sharedTask.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (sharedTask.IsCompleted)
            {
                _inflightTrajectoryLoads.TryRemove(cacheKey, out _);
            }
        }
    }

    private async Task<DroneTrajectorySummary> LoadAndSimplifyFlightTrajectoryCoreAsync(
        UnifiedFootageItem item,
        string cacheKey)
    {
        try
        {
            string? srtPath = !string.IsNullOrWhiteSpace(item.LocalSrtPath) && File.Exists(item.LocalSrtPath)
                ? item.LocalSrtPath
                : null;

            if (srtPath is null && !string.IsNullOrWhiteSpace(item.StagingFilePath))
            {
                string stagedSrt = Path.ChangeExtension(item.StagingFilePath, ".SRT");
                if (File.Exists(stagedSrt))
                {
                    srtPath = stagedSrt;
                }
            }

            if (srtPath is null && !string.IsNullOrWhiteSpace(item.CloudFileId))
            {
                srtPath = CloudStreams.TryGetCachedCompanionSrtPath(item.CloudFileId);
            }

            bool triedCloudDownload = false;
            if (srtPath is null && item.CloudHasCompanionSrt && !string.IsNullOrWhiteSpace(item.CloudFileId))
            {
                triedCloudDownload = true;
                var acc = ResolveCloudAccountForItem(item);
                if (acc is not null)
                {
                    srtPath = await CloudStreams.TryFetchCompanionSrtAsync(
                        acc,
                        item.CloudFileId,
                        item.BaseName).ConfigureAwait(false);
                }
            }

            if (string.IsNullOrWhiteSpace(srtPath) || !File.Exists(srtPath))
            {
                // Do not permanently cache transient cloud download failures so retry on next hover works
                if (!triedCloudDownload)
                {
                    _flightTrajectoryCache[cacheKey] = DroneTrajectorySummary.Empty;
                }
                return DroneTrajectorySummary.Empty;
            }

            var frames = await SrtParser.ParseFileAsync(srtPath).ConfigureAwait(false);
            var fullTrajectory = TelemetryTrajectoryBuilder.Build(frames);
            var simplified = FlightMapEngine.SimplifyTrajectoryForRendering(fullTrajectory, maxPoints: 480);

            _flightTrajectoryCache[cacheKey] = simplified;
            return simplified;
        }
        catch
        {
            return DroneTrajectorySummary.Empty;
        }
    }

    public async Task<AppUpdateCheckResult> CheckForAppUpdatesAsync(bool isManualUserCheck)
    {
        var checkResult = await Task.Run(() => UpdateService.CheckForUpdatesAsync()).ConfigureAwait(false);

        RunOnUi(() =>
        {
            if (checkResult.IsUpdateAvailable)
            {
                LatestUpdateInfo = checkResult;
                UpdatePillText = Loc.Format("UpdateVersionPillFormat", checkResult.LatestVersion);
                IsUpdateAvailable = true;

                if (isManualUserCheck)
                {
                    _ = App.MainAppWindow?.ShowAppUpdateDialogAsync(checkResult);
                }
                else
                {
                    RaiseToast(Loc.Format("UpdateAvailableToastFormat", checkResult.LatestVersion));
                }
            }
            else if (isManualUserCheck)
            {
                RaiseToast(checkResult.StatusMessage);
            }
        });

        return checkResult;
    }

    public async Task<IReadOnlyList<AppReleaseChangelogEntry>> LoadReleaseChangelogsAsync(bool forceRefresh = false)
    {
        if (!forceRefresh && _releaseChangelogs.Count == 0)
        {
            _releaseChangelogs = UpdateService.GetCachedOrEmbeddedChangelogs();
        }

        var loaded = await Task.Run(() => UpdateService.FetchReleaseChangelogsAsync(forceRefresh)).ConfigureAwait(false);
        _releaseChangelogs = loaded;
        return loaded;
    }

    public void ShowPostUpdateChangelogCard(PostUpdateChangelogNotification notification)
    {
        _activePostUpdateNotification = notification;
        ApplyPostUpdateCardTexts(notification);
        PostUpdateVersionBadgeText = $"v{notification.CurrentVersion}";
        PostUpdateChangelogMarkdown = string.IsNullOrWhiteSpace(notification.ReleaseNotesMarkdown)
            ? Loc["UpdateDlgDefaultNotes"]
            : notification.ReleaseNotesMarkdown.Trim();
        IsPostUpdateChangelogVisible = true;
    }

    private void ApplyPostUpdateCardTexts(PostUpdateChangelogNotification notification)
    {
        PostUpdateChangelogHeaderText = Loc.Format("PostUpdateCardHeaderFormat", notification.CurrentVersion);
        PostUpdateChangelogSubtitleText = !string.IsNullOrWhiteSpace(notification.PreviousVersion) &&
                                          !string.Equals(notification.PreviousVersion, notification.CurrentVersion, StringComparison.OrdinalIgnoreCase)
            ? Loc.Format("PostUpdateCardSubtitleFormat", notification.PreviousVersion, notification.CurrentVersion)
            : notification.Title;
    }

    [RelayCommand]
    public void DismissPostUpdateChangelogCard()
    {
        IsPostUpdateChangelogVisible = false;
    }

    [RelayCommand]
    public void ToggleUploadWidgetMinimize()
    {
        IsUploadWidgetMinimized = !IsUploadWidgetMinimized;
    }

    [RelayCommand]
    public void DismissUploadWidget()
    {
        if (HasActiveTransfers)
        {
            IsUploadWidgetMinimized = true;
        }
        else
        {
            IsUploadWidgetVisible = false;
        }
    }

    [RelayCommand]
    public void CancelCopyOperation()
    {
        try { _copyCts?.Cancel(); } catch { }
    }

    [RelayCommand]
    public void DismissCopyWidget()
    {
        if (!IsCopyRunning)
        {
            IsCopyWidgetVisible = false;
        }
    }

    [RelayCommand]
    public void OpenCopyDestinationFolder()
    {
        if (string.IsNullOrWhiteSpace(LastCopyDestinationFolder))
        {
            return;
        }

        Helpers.NativeFileDialogs.OpenFolderInExplorerOffThread(LastCopyDestinationFolder, _lastCopiedHighlightFilePath);
    }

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
            _ = Task.Run(async () =>
            {
                try
                {
                    string currentVerStr = AppUpdateService.GetCurrentVersionString();
                    string previousSeenVer = loadedSettings.LastSeenAppVersion;

                    var postUpdate = await UpdateService.TryResolvePostUpdateNotificationAsync(
                        previousSeenVer,
                        Program.LaunchedFromPostUpdate).ConfigureAwait(false);

                    if (!string.Equals(previousSeenVer, currentVerStr, StringComparison.OrdinalIgnoreCase))
                    {
                        loadedSettings.LastSeenAppVersion = currentVerStr;
                        await Database.SaveSettingsAsync(loadedSettings).ConfigureAwait(false);
                    }

                    if (postUpdate is not null)
                    {
                        await Task.Delay(650).ConfigureAwait(false);
                        RunOnUi(() => ShowPostUpdateChangelogCard(postUpdate));
                    }
                }
                catch (Exception ex)
                {
                    AppDiagnosticsLogger.LogWarning("AutoUpdate", $"Gagal mengecek changelog pasca-pembaruan: {ex.Message}");
                }
            });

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

    partial void OnActiveTargetAccountChanged(GoogleAccountProfile? oldValue, GoogleAccountProfile? newValue)
    {
        if (oldValue is not null && _activeAccountPropHandler is not null)
        {
            oldValue.PropertyChanged -= _activeAccountPropHandler;
        }

        if (newValue is not null)
        {
            _activeAccountPropHandler ??= (_, _) =>
            {
                OnPropertyChanged(nameof(ActiveAccountQuotaBarVisibility));
                OnPropertyChanged(nameof(ActiveAccountCompactInitials));
                OnPropertyChanged(nameof(ActiveAccountPillText));
                OnPropertyChanged(nameof(ActiveAccountDisplayEmail));
                OnPropertyChanged(nameof(ActiveAccountQuotaDisplay));
                OnPropertyChanged(nameof(ActiveAccountTooltipText));
            };
            newValue.PropertyChanged += _activeAccountPropHandler;
        }
    }

    private async Task HealAccountsMetadataInBackgroundAsync(List<GoogleAccountProfile>? initialSnapshots = null)
    {
        var snapshots = initialSnapshots ?? await Database.GetAccountsAsync().ConfigureAwait(false);
        bool anyUpdated = false;
        foreach (var snap in snapshots)
        {
            if (snap.IsRcloneProvider)
            {
                var (updated, _, _, _, _) = await RcloneService.TryHealAccountProfileAsync(snap).ConfigureAwait(false);
                if (updated) anyUpdated = true;
            }
            else
            {
                bool updated = await AuthService.TryRefreshAccountProfileAsync(snap).ConfigureAwait(false);
                if (updated) anyUpdated = true;
            }
        }

        if (anyUpdated)
        {
            await ReloadAccountsAsync().ConfigureAwait(false);
        }
    }

    public async Task ReloadAccountsAsync()
    {
        var list = await Task.Run(() => Database.GetAccountsAsync()).ConfigureAwait(false);
        RunOnUi(() =>
        {
            Accounts.Clear();
            foreach (var acc in list) Accounts.Add(acc);
            ActiveTargetAccount = Accounts.FirstOrDefault(a => a.IsActiveUploadTarget) ?? Accounts.FirstOrDefault();
        });
    }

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

    [RelayCommand]
    public Task TriggerRescanAsync()
    {
        _ = Task.Run(ScanAllSourcesAndRebuildTimelineAsync);
        return Task.CompletedTask;
    }

    public async Task ScanAllSourcesAndRebuildTimelineAsync()
    {
        var prevCts = Interlocked.Exchange(ref _activeScanCts, new CancellationTokenSource());
        prevCts?.Cancel();
        prevCts?.Dispose();
        var scanToken = _activeScanCts!.Token;

        try
        {
            RunOnUi(() =>
            {
                IsScanning = true;
                StatusBannerText = Loc["ScanSourcesStatus"];
            });

            var (detectedDrives, watchedRecords, allScannedLocal, uncachedLocals, cloudFiles, jobs, footageGeoMap, labelSnapshots, persistedTags) = await Task.Run(async () =>
            {
                await GeocodingService.EnsureCacheLoadedAsync().ConfigureAwait(false);
                var geoMap = await Database.LoadAllFootageGeoCacheAsync().ConfigureAwait(false);
                var labels = await Database.LoadAllFootageLabelsAsync().ConfigureAwait(false);
                var pTags = await Database.LoadAllPersistedTagSummariesAsync().ConfigureAwait(false);

                var drives = Scanner.GetDetectedRemovableDrives();
                var watched = await Database.GetWatchedFoldersAsync().ConfigureAwait(false);
                var locals = new List<ScannedLocalFootage>();

                foreach (var drive in drives)
                {
                    scanToken.ThrowIfCancellationRequested();
                    var found = await Scanner.ScanDirectoryAsync(drive.DriveRoot, drive.VolumeSerial, isRemovableDrive: true, scanToken).ConfigureAwait(false);
                    locals.AddRange(found);
                }

                foreach (var wf in watched)
                {
                    scanToken.ThrowIfCancellationRequested();
                    if (Directory.Exists(wf.FolderPath))
                    {
                        var found = await Scanner.ScanDirectoryAsync(wf.FolderPath, wf.FolderPath, isRemovableDrive: false, scanToken).ConfigureAwait(false);
                        locals.AddRange(found);
                    }
                }

                locals = locals
                    .GroupBy(f => f.PrimaryFilePath, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .ToList();

                var cacheMap = await Database.LoadAllHashCacheAsync().ConfigureAwait(false);
                var cFiles = await Database.GetActiveCloudFilesAsync().ConfigureAwait(false);
                var dbJobs = await Database.GetUploadJobsAsync().ConfigureAwait(false);

                var cloudSizes = cFiles
                    .Where(cf => !cf.IsTrashed && cf.SizeBytes > 0)
                    .Select(cf => cf.SizeBytes)
                    .ToHashSet();

                var needHash = new List<ScannedLocalFootage>();

                foreach (var item in locals)
                {
                    if (cacheMap.TryGetValue((item.VolumeId, item.RelativePath), out var cached) &&
                        cached.SizeBytes == item.SizeBytes &&
                        cached.LastWriteUtcTicks == item.LastWriteUtcTicks &&
                        !string.IsNullOrWhiteSpace(cached.Md5Checksum))
                    {
                        item.Md5Checksum = cached.Md5Checksum;
                    }
                    else if (cloudSizes.Contains(item.SizeBytes))
                    {
                        needHash.Add(item);
                    }
                }

                return (drives, watched, locals, needHash, cFiles, dbJobs, geoMap, labels, pTags);
            }, scanToken).ConfigureAwait(false);

            var initialUnified = await Task.Run(async () =>
            {
                var cat = ComparisonEngine.BuildUnifiedCatalog(allScannedLocal, cloudFiles, jobs);
                foreach (var item in cat)
                {
                    if (string.IsNullOrWhiteSpace(item.ThumbnailPath))
                    {
                        item.ThumbnailPath = ThumbnailService.TryResolveCachedThumbnail(
                            item.Md5Checksum ?? item.CloudMd5Checksum,
                            item.CloudFileId,
                            item.FileName,
                            item.SizeBytes);
                    }
                }

                var linkedGeo = HydrateCachedAndLocalLocations(cat, footageGeoMap);
                if (linkedGeo.Count > 0)
                {
                    await Database.UpsertFootageGeoBatchAsync(linkedGeo).ConfigureAwait(false);
                }

                var linkedLabels = FootageLabelEngine.HydrateCatalogLabels(cat, labelSnapshots);
                if (linkedLabels.Count > 0)
                {
                    await Database.LinkFootageLabelKeysBatchAsync(linkedLabels).ConfigureAwait(false);
                }

                var healedCloudCaptures = CollectHealedCloudCaptureTimes(cat, cloudFiles);
                if (healedCloudCaptures.Count > 0)
                {
                    await Database.UpdateCloudFileCaptureTimesBatchAsync(healedCloudCaptures).ConfigureAwait(false);
                }

                FootageComparisonEngine.UpdateRemovableDriveMetrics(detectedDrives, cat);
                UpdateWatchedFolderCounts(watchedRecords, cat);
                return cat;
            }, scanToken).ConfigureAwait(false);

            HookSelectionListeners(initialUnified);
            _masterCatalog = initialUnified;

            RunOnUi(() =>
            {
                _persistedTagSummaries = persistedTags;
                RemovableDrives.Clear();
                foreach (var d in detectedDrives) RemovableDrives.Add(d);
                PrimarySdCard = RemovableDrives.FirstOrDefault(d => d.IsDroneCard) ?? RemovableDrives.FirstOrDefault();
                HasDetectedSdCard = PrimarySdCard is not null;

                WatchedFolders.Clear();
                foreach (var w in watchedRecords) WatchedFolders.Add(w);

                RebuildFilteredGroupsOnUi();

                if (uncachedLocals.Count == 0)
                {
                    IsScanning = false;
                    StatusBannerText = string.Empty;
                }
                else
                {
                    StatusBannerText = Loc.Format("ScanVerifyDuplicatesFormat", uncachedLocals.Count);
                }
            });

            if (uncachedLocals.Count > 0)
            {
                long lastStatusTick = 0;
                int done = 0;
                int totalToHash = uncachedLocals.Count;

                await Task.Run(async () =>
                {
                    foreach (var uncached in uncachedLocals)
                    {
                        scanToken.ThrowIfCancellationRequested();
                        done++;

                        long nowTick = Environment.TickCount64;
                        if (nowTick - lastStatusTick >= 200 || done == totalToHash)
                        {
                            lastStatusTick = nowTick;
                            int capturedDone = done;
                            string capturedName = uncached.FileName;
                            RunOnUi(() => StatusBannerText = Loc.Format("ScanVerifyProgressFormat", capturedDone, totalToHash, capturedName));
                        }

                        string md5 = await StreamingHashService.ComputeFileMd5Async(uncached.PrimaryFilePath, null, scanToken).ConfigureAwait(false);
                        uncached.Md5Checksum = md5;
                        await Database.UpsertCachedMd5Async(
                            uncached.VolumeId,
                            uncached.RelativePath,
                            uncached.SizeBytes,
                            uncached.LastWriteUtcTicks,
                            md5).ConfigureAwait(false);
                    }
                }, scanToken).ConfigureAwait(false);

                var reconciled = await Task.Run(async () =>
                {
                    var cat = ComparisonEngine.BuildUnifiedCatalog(allScannedLocal, cloudFiles, jobs);
                    foreach (var item in cat)
                    {
                        if (string.IsNullOrWhiteSpace(item.ThumbnailPath))
                        {
                            item.ThumbnailPath = ThumbnailService.TryResolveCachedThumbnail(
                                item.Md5Checksum ?? item.CloudMd5Checksum,
                                item.CloudFileId,
                                item.FileName,
                                item.SizeBytes);
                        }
                    }

                    var linkedGeo = HydrateCachedAndLocalLocations(cat, footageGeoMap);
                    if (linkedGeo.Count > 0)
                    {
                        await Database.UpsertFootageGeoBatchAsync(linkedGeo).ConfigureAwait(false);
                    }

                    var refreshedLabels = await Database.LoadAllFootageLabelsAsync().ConfigureAwait(false);
                    var linkedLabels = FootageLabelEngine.HydrateCatalogLabels(cat, refreshedLabels);
                    if (linkedLabels.Count > 0)
                    {
                        await Database.LinkFootageLabelKeysBatchAsync(linkedLabels).ConfigureAwait(false);
                    }

                    var healedCloudCaptures = CollectHealedCloudCaptureTimes(cat, cloudFiles);
                    if (healedCloudCaptures.Count > 0)
                    {
                        await Database.UpdateCloudFileCaptureTimesBatchAsync(healedCloudCaptures).ConfigureAwait(false);
                    }

                    FootageComparisonEngine.UpdateRemovableDriveMetrics(detectedDrives, cat);
                    UpdateWatchedFolderCounts(watchedRecords, cat);
                    return cat;
                }, scanToken).ConfigureAwait(false);

                HookSelectionListeners(reconciled);
                _masterCatalog = reconciled;

                RunOnUi(() =>
                {
                    RebuildFilteredGroupsOnUi();
                    IsScanning = false;
                    StatusBannerText = string.Empty;
                });
            }

            var itemsToEnrich = _masterCatalog
                .Where(x => x.HasLocalSource && string.IsNullOrWhiteSpace(x.ThumbnailPath))
                .ToList();
            if (itemsToEnrich.Count > 0)
            {
                _ = Task.Run(async () =>
                {
                    var pendingUiBatch = new List<(UnifiedFootageItem Item, EnrichedMediaResult Result)>(8);

                    foreach (var item in itemsToEnrich)
                    {
                        if (scanToken.IsCancellationRequested) break;

                        var res = await ThumbnailService.ExtractMetadataAndThumbnailOffThreadAsync(
                            item.LocalFilePath,
                            item.LocalProxyPath,
                            item.FileName,
                            item.SizeBytes,
                            item.Md5Checksum,
                            item.IsVideo,
                            item.Width,
                            item.Height,
                            item.DurationMs,
                            scanToken).ConfigureAwait(false);

                        if (res is not null)
                        {
                            pendingUiBatch.Add((item, res));
                        }

                        if (pendingUiBatch.Count >= 6)
                        {
                            var batchSnapshot = pendingUiBatch.ToArray();
                            pendingUiBatch.Clear();
                            ApplyThumbnailBatchOnUi(batchSnapshot);
                        }
                    }

                    if (pendingUiBatch.Count > 0 && !scanToken.IsCancellationRequested)
                    {
                        var finalBatch = pendingUiBatch.ToArray();
                        ApplyThumbnailBatchOnUi(finalBatch);
                    }
                }, scanToken);
            }

            // Enrich Cloud-Only items missing local thumbnails by fetching & caching Google Drive high-DPI thumbnails
            var cloudItemsMissingThumb = _masterCatalog
                .Where(x => !x.HasLocalSource && string.IsNullOrWhiteSpace(x.ThumbnailPath) && !string.IsNullOrWhiteSpace(x.CloudFileId))
                .ToList();

            if (cloudItemsMissingThumb.Count > 0)
            {
                var accountsSnapshot = await Database.GetAccountsAsync().ConfigureAwait(false);
                _ = Task.Run(async () =>
                {
                    var batchLock = new object();
                    var pendingCloudBatch = new List<(UnifiedFootageItem Item, string CachedPath)>(6);

                    await Parallel.ForEachAsync(
                        cloudItemsMissingThumb,
                        new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = scanToken },
                        async (cloudItem, innerCt) =>
                        {
                            var acc = accountsSnapshot.FirstOrDefault(a => a.AccountId == cloudItem.CloudAccountId)
                                      ?? accountsSnapshot.FirstOrDefault(a => string.Equals(a.Email, cloudItem.CloudAccountEmail, StringComparison.OrdinalIgnoreCase))
                                      ?? accountsSnapshot.FirstOrDefault();
                            if (acc is null) return;

                            string destJpg = ThumbnailService.GetCanonicalThumbCachePath(
                                cloudItem.CloudMd5Checksum ?? cloudItem.Md5Checksum,
                                cloudItem.CloudFileId,
                                cloudItem.FileName,
                                cloudItem.SizeBytes);

                            string? downloaded = await CloudStreams.TryFetchAndCacheCloudThumbnailAsync(
                                acc,
                                cloudItem.CloudFileId!,
                                destJpg,
                                innerCt).ConfigureAwait(false);

                            if (string.IsNullOrWhiteSpace(downloaded)) return;

                            await Database.UpdateCloudFileThumbnailPathAsync(cloudItem.CloudFileId!, downloaded).ConfigureAwait(false);

                            (UnifiedFootageItem Item, string Path)[]? flushSnap = null;
                            lock (batchLock)
                            {
                                pendingCloudBatch.Add((cloudItem, downloaded));
                                if (pendingCloudBatch.Count >= 4)
                                {
                                    flushSnap = pendingCloudBatch.ToArray();
                                    pendingCloudBatch.Clear();
                                }
                            }

                            if (flushSnap is not null)
                            {
                                RunOnUi(() =>
                                {
                                    foreach (var (it, path) in flushSnap)
                                    {
                                        if (string.IsNullOrWhiteSpace(it.ThumbnailPath)) it.ThumbnailPath = path;
                                    }
                                });
                            }
                        }).ConfigureAwait(false);

                    (UnifiedFootageItem Item, string Path)[]? finalSnap = null;
                    lock (batchLock)
                    {
                        if (pendingCloudBatch.Count > 0)
                        {
                            finalSnap = pendingCloudBatch.ToArray();
                            pendingCloudBatch.Clear();
                        }
                    }

                    if (finalSnap is not null && !scanToken.IsCancellationRequested)
                    {
                        RunOnUi(() =>
                        {
                            foreach (var (it, path) in finalSnap)
                            {
                                if (string.IsNullOrWhiteSpace(it.ThumbnailPath)) it.ThumbnailPath = path;
                            }
                        });
                    }
                }, scanToken);
            }

            _ = Task.Run(() => EnrichMissingLocationsInBackgroundAsync(_masterCatalog, scanToken), scanToken);
            _ = Task.Run(() => SyncAllAccountsCloudLabelsInBackgroundAsync(scanToken), scanToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                IsScanning = false;
                StatusBannerText = string.Empty;
                RaiseToast(Loc.Format("ScanStoppedToastFormat", ex.Message));
            });
        }
    }

    private List<(string DriveFileId, DateTime CaptureTimeUtc)> CollectHealedCloudCaptureTimes(
        IList<UnifiedFootageItem> catalog,
        IReadOnlyList<CloudFileRecord> rawCloudFiles)
    {
        var cloudById = rawCloudFiles
            .Where(c => !string.IsNullOrWhiteSpace(c.DriveFileId))
            .GroupBy(c => c.DriveFileId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var healed = new List<(string DriveFileId, DateTime CaptureTimeUtc)>();

        foreach (var item in catalog)
        {
            if (string.IsNullOrWhiteSpace(item.CloudFileId)) continue;

            // If a Cloud-Only clip has a cached companion .SRT with an embedded camera timestamp, refine its CaptureTimeLocal
            if (!item.HasLocalSource)
            {
                string? cachedSrt = CloudStreams.TryGetCachedCompanionSrtPath(item.CloudFileId);
                if (!string.IsNullOrWhiteSpace(cachedSrt) &&
                    FootageTimestampResolver.TryExtractTimestampFromSrtFile(cachedSrt, out var srtLocal) &&
                    srtLocal < item.CaptureTimeLocal)
                {
                    item.CaptureTimeLocal = srtLocal;
                }
            }

            if (!FootageTimestampResolver.IsPlausibleCaptureTime(item.CaptureTimeLocal)) continue;
            if (!cloudById.TryGetValue(item.CloudFileId, out var dbCloud)) continue;

            DateTime itemUtc = FootageTimestampResolver.NormalizeUtcCaptureTime(item.CaptureTimeLocal);
            DateTime dbUtc = FootageTimestampResolver.NormalizeUtcCaptureTime(dbCloud.CaptureTimeUtc);

            // Persist exact capture timestamp back to cloud_files when local SD/watched source or SRT healed a stale sync/fallback timestamp
            bool sameDayLocalRefinement = item.HasLocalSource &&
                                          DateOnly.FromDateTime(item.CaptureTimeLocal) == DateOnly.FromDateTime(dbUtc.ToLocalTime());
            if (Math.Abs((itemUtc - dbUtc).TotalSeconds) > 30.0 && (itemUtc < dbUtc || sameDayLocalRefinement))
            {
                dbCloud.CaptureTimeUtc = itemUtc;
                healed.Add((item.CloudFileId, itemUtc));
            }
        }

        return healed;
    }

    private static List<string> BuildFootageGeoKeys(UnifiedFootageItem item)
    {
        var keys = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(item.CloudFileId))
        {
            keys.Add($"DRIVE::{item.CloudFileId}");
        }
        if (!string.IsNullOrWhiteSpace(item.Md5Checksum))
        {
            keys.Add($"MD5::{item.Md5Checksum.ToLowerInvariant()}");
        }
        if (!string.IsNullOrWhiteSpace(item.CloudMd5Checksum) &&
            !string.Equals(item.CloudMd5Checksum, item.Md5Checksum, StringComparison.OrdinalIgnoreCase))
        {
            keys.Add($"MD5::{item.CloudMd5Checksum.ToLowerInvariant()}");
        }
        if (!string.IsNullOrWhiteSpace(item.LocalSrtPath))
        {
            keys.Add($"LOCAL::{item.LocalSrtPath}");
        }
        return keys;
    }

    private List<(string CacheKey, double Latitude, double Longitude, string LocationName)> HydrateCachedAndLocalLocations(
        IList<UnifiedFootageItem> catalog,
        IReadOnlyDictionary<string, (double Latitude, double Longitude, string LocationName)> footageGeoMap)
    {
        var entriesToPersist = new List<(string CacheKey, double Latitude, double Longitude, string LocationName)>();

        foreach (var item in catalog)
        {
            bool foundInFootageCache = false;
            foreach (var key in BuildFootageGeoKeys(item))
            {
                if (footageGeoMap.TryGetValue(key, out var cachedGeo))
                {
                    item.Latitude = cachedGeo.Latitude;
                    item.Longitude = cachedGeo.Longitude;
                    if (!string.IsNullOrWhiteSpace(cachedGeo.LocationName))
                    {
                        item.LocationName = cachedGeo.LocationName;
                    }
                    foundInFootageCache = true;
                    break;
                }
            }

            if (!item.Latitude.HasValue || !item.Longitude.HasValue)
            {
                string? srtPath = !string.IsNullOrWhiteSpace(item.LocalSrtPath) && File.Exists(item.LocalSrtPath)
                    ? item.LocalSrtPath
                    : CloudStreams.TryGetCachedCompanionSrtPath(item.CloudFileId);

                if (!string.IsNullOrWhiteSpace(srtPath))
                {
                    var gps = SrtParser.TryExtractRepresentativeGpsFromFile(srtPath);
                    if (gps.HasValue)
                    {
                        item.Latitude = gps.Value.Latitude;
                        item.Longitude = gps.Value.Longitude;
                    }
                }
            }

            if (item.Latitude.HasValue && item.Longitude.HasValue && string.IsNullOrWhiteSpace(item.LocationName))
            {
                string? cachedLocation = GeocodingService.TryGetCachedLocation(item.Latitude.Value, item.Longitude.Value);
                if (!string.IsNullOrWhiteSpace(cachedLocation))
                {
                    item.LocationName = cachedLocation;
                    foreach (var key in BuildFootageGeoKeys(item))
                    {
                        if (!footageGeoMap.TryGetValue(key, out var existing) || string.IsNullOrWhiteSpace(existing.LocationName))
                        {
                            entriesToPersist.Add((key, item.Latitude.Value, item.Longitude.Value, cachedLocation));
                        }
                    }
                }
            }
            else if (foundInFootageCache && item.Latitude.HasValue && item.Longitude.HasValue && !string.IsNullOrWhiteSpace(item.LocationName))
            {
                foreach (var key in BuildFootageGeoKeys(item))
                {
                    if (!footageGeoMap.ContainsKey(key))
                    {
                        entriesToPersist.Add((key, item.Latitude.Value, item.Longitude.Value, item.LocationName));
                    }
                }
            }
        }

        FootageComparisonEngine.PropagateSameFlightLocations(catalog);
        return entriesToPersist;
    }

    private async Task EnrichMissingLocationsInBackgroundAsync(
        IReadOnlyList<UnifiedFootageItem> catalogSnapshot,
        CancellationToken scanToken)
    {
        try
        {
            await GeocodingService.EnsureCacheLoadedAsync().ConfigureAwait(false);

            var pendingCoordsLock = new object();
            var itemsWithCoords = new List<(UnifiedFootageItem Item, double Lat, double Lon, bool NewlyDownloaded)>();

            foreach (var item in catalogSnapshot)
            {
                if (item.Latitude.HasValue && item.Longitude.HasValue && string.IsNullOrWhiteSpace(item.LocationName))
                {
                    itemsWithCoords.Add((item, item.Latitude.Value, item.Longitude.Value, false));
                }
            }

            var itemsNeedingCloudSrt = catalogSnapshot
                .Where(x => x.CloudHasCompanionSrt &&
                            !x.Latitude.HasValue &&
                            string.IsNullOrWhiteSpace(x.LocalSrtPath) &&
                            !string.IsNullOrWhiteSpace(x.CloudFileId))
                .ToList();

            if (itemsNeedingCloudSrt.Count > 0)
            {
                RunOnUi(() => IsIndexingFlightCoordinates = true);
                var accountsSnapshot = await Database.GetAccountsAsync().ConfigureAwait(false);
                await Parallel.ForEachAsync(
                    itemsNeedingCloudSrt,
                    new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = scanToken },
                    async (cloudItem, innerCt) =>
                    {
                        var acc = accountsSnapshot.FirstOrDefault(a => a.AccountId == cloudItem.CloudAccountId)
                                  ?? accountsSnapshot.FirstOrDefault(a => string.Equals(a.Email, cloudItem.CloudAccountEmail, StringComparison.OrdinalIgnoreCase))
                                  ?? accountsSnapshot.FirstOrDefault();
                        if (acc is null) return;

                        string? srtPath = await CloudStreams.TryFetchCompanionSrtAsync(
                            acc,
                            cloudItem.CloudFileId!,
                            cloudItem.BaseName,
                            innerCt).ConfigureAwait(false);

                        if (string.IsNullOrWhiteSpace(srtPath)) return;

                        var gps = SrtParser.TryExtractRepresentativeGpsFromFile(srtPath);
                        if (gps.HasValue)
                        {
                            lock (pendingCoordsLock)
                            {
                                itemsWithCoords.Add((cloudItem, gps.Value.Latitude, gps.Value.Longitude, true));
                            }
                        }
                    }).ConfigureAwait(false);
            }

            if (scanToken.IsCancellationRequested || itemsWithCoords.Count == 0)
            {
                return;
            }

            var newlyDownloadedList = itemsWithCoords.Where(x => x.NewlyDownloaded).ToList();
            var rawDownloadedEntries = newlyDownloadedList
                .SelectMany(x => BuildFootageGeoKeys(x.Item).Select(k => (k, x.Lat, x.Lon, string.Empty)))
                .ToList();
            if (rawDownloadedEntries.Count > 0)
            {
                await Database.UpsertFootageGeoBatchAsync(rawDownloadedEntries).ConfigureAwait(false);

                // Publish newly discovered cloud GPS coordinates immediately so Flight Map pins appear without waiting for rate-limited reverse geocoding
                RunOnUi(() =>
                {
                    if (scanToken.IsCancellationRequested) return;
                    foreach (var entry in newlyDownloadedList)
                    {
                        entry.Item.Latitude = entry.Lat;
                        entry.Item.Longitude = entry.Lon;
                    }
                    CatalogUpdated?.Invoke(this, EventArgs.Empty);
                });
            }

            var gridGroups = itemsWithCoords
                .GroupBy(x => ReverseGeocodingService.BuildGridKey(x.Lat, x.Lon), StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var grp in gridGroups)
            {
                if (scanToken.IsCancellationRequested) break;

                var rep = grp.First();
                string? locationName = await GeocodingService.ResolveLocationAsync(rep.Lat, rep.Lon, scanToken).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(locationName))
                {
                    continue;
                }

                var geoEntries = grp
                    .SelectMany(x => BuildFootageGeoKeys(x.Item).Select(k => (k, x.Lat, x.Lon, locationName)))
                    .ToList();

                if (geoEntries.Count > 0)
                {
                    await Database.UpsertFootageGeoBatchAsync(geoEntries).ConfigureAwait(false);
                }

                var resolvedGroupItems = grp.ToList();
                RunOnUi(() =>
                {
                    if (scanToken.IsCancellationRequested) return;

                    foreach (var entry in resolvedGroupItems)
                    {
                        entry.Item.Latitude = entry.Lat;
                        entry.Item.Longitude = entry.Lon;
                        entry.Item.LocationName = locationName;
                    }

                    FootageComparisonEngine.PropagateSameFlightLocations(_masterCatalog);

                    if (!string.IsNullOrWhiteSpace(SearchQuery))
                    {
                        RebuildFilteredGroupsOnUi();
                    }
                    else
                    {
                        RefreshTimelineGroupMetadataOnUi();
                        CatalogUpdated?.Invoke(this, EventArgs.Empty);
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.LogWarning("Geolocation", $"Background reverse-geocoding terhenti: {ex.Message}");
        }
        finally
        {
            RunOnUi(() => IsIndexingFlightCoordinates = false);
        }
    }

    private void RefreshTimelineGroupMetadataOnUi()
    {
        foreach (var g in TimelineGroups)
        {
            g.RefreshMetadata(Loc.LanguageCode);
        }
        foreach (var g in FavoritesGroups)
        {
            g.RefreshMetadata(Loc.LanguageCode);
        }
    }

    private void ApplyThumbnailBatchOnUi((UnifiedFootageItem Item, EnrichedMediaResult Result)[] batch)
    {
        RunOnUi(() =>
        {
            foreach (var (item, res) in batch)
            {
                item.Width = res.Width;
                item.Height = res.Height;
                item.DurationMs = res.DurationMs;
                if (!string.IsNullOrWhiteSpace(res.ThumbnailPath) && string.IsNullOrWhiteSpace(item.ThumbnailPath))
                {
                    item.ThumbnailPath = res.ThumbnailPath;
                }
            }
        });
    }

    private void HookSelectionListeners(List<UnifiedFootageItem> items)
    {
        foreach (var item in items)
        {
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(UnifiedFootageItem.IsSelected))
                {
                    UpdateSelectionMetrics();
                }
            };
        }
    }

    private static void UpdateWatchedFolderCounts(List<WatchedFolderRecord> watchedRecords, List<UnifiedFootageItem> unified)
    {
        foreach (var wf in watchedRecords)
        {
            var inFolder = unified.Where(u => u.LocalFilePath?.StartsWith(wf.FolderPath, StringComparison.OrdinalIgnoreCase) == true).ToList();
            wf.TotalClips = inFolder.Count;
            wf.SyncedClips = inFolder.Count(u => u.IsSyncedSafe);
            wf.PendingClips = inFolder.Count(u => !u.IsSyncedSafe);
            wf.NotifyLocalizationChanged();
        }
    }

    public void RebuildFilteredGroupsOnUi()
    {
        AllCount = _masterCatalog.Count;
        PendingCount = _masterCatalog.Count(i => i.IsPendingUpload || i.IsActivelyTransferring);
        SyncedCount = _masterCatalog.Count(i => i.IsSyncedSafe);
        OnSdCount = _masterCatalog.Count(i => i.HasLocalSource);

        var groups = ComparisonEngine.BuildTimelineGroups(
            _masterCatalog,
            StatusFilter,
            MediaFilter,
            AccountFilterId,
            SearchQuery,
            Loc.LanguageCode);

        TimelineGroups.Clear();
        foreach (var g in groups)
        {
            g.CardWidth = CardWidth;
            g.CardHeight = TimelineCardHeight;
            TimelineGroups.Add(g);
        }

        IsEmptyTimeline = TimelineGroups.Count == 0;
        RebuildFavoritesGroupsOnUi();
        UpdateSelectionMetrics();
        CatalogUpdated?.Invoke(this, EventArgs.Empty);
    }

    public void RebuildFavoritesGroupsOnUi()
    {
        LabeledFootageCount = _masterCatalog.Count(i => i.HasFavoriteOrTags);
        FavoritesOnlyCount = _masterCatalog.Count(i => i.IsFavorite);
        TaggedOnlyCount = _masterCatalog.Count(i => i.HasTags);

        var tagSummaries = FootageLabelEngine.BuildCatalogTagSummaries(_masterCatalog);
        CatalogTags.Clear();
        foreach (var tag in tagSummaries)
        {
            CatalogTags.Add(tag);
        }
        DistinctTagCount = CatalogTags.Count;

        if (!string.IsNullOrWhiteSpace(SelectedTagFilter) &&
            !CatalogTags.Any(t => string.Equals(t.Name, SelectedTagFilter, StringComparison.OrdinalIgnoreCase)))
        {
            _suppressFavoritesRebuild = true;
            try
            {
                SelectedTagFilter = null;
            }
            finally
            {
                _suppressFavoritesRebuild = false;
            }
        }

        var labeledItems = FootageLabelEngine.FilterLabeledCatalog(
            _masterCatalog,
            FavoritesFilter,
            SelectedTagFilter);

        var groups = ComparisonEngine.BuildTimelineGroups(
            labeledItems,
            TimelineFilterMode.All,
            FavoritesMediaFilter,
            accountIdFilter: null,
            searchQuery: SearchQuery,
            languageCode: Loc.LanguageCode);

        FavoritesGroups.Clear();
        foreach (var g in groups)
        {
            g.CardWidth = CardWidth;
            g.CardHeight = TimelineCardHeight;
            FavoritesGroups.Add(g);
        }

        IsEmptyFavoritesView = FavoritesGroups.Count == 0;
        FavoritesStatsSummaryText = Loc.Format(
            "FavoritesStatsFormat",
            LabeledFootageCount,
            FavoritesOnlyCount,
            DistinctTagCount);
    }

    public void ResetFavoritesFilters()
    {
        _suppressFavoritesRebuild = true;
        try
        {
            FavoritesFilter = FavoritesFilterMode.AllLabeled;
            FavoritesMediaFilter = MediaFilterMode.AllMedia;
            SelectedTagFilter = null;
        }
        finally
        {
            _suppressFavoritesRebuild = false;
        }

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            SearchQuery = string.Empty;
        }
        else
        {
            RebuildFavoritesGroupsOnUi();
        }
    }

    partial void OnFavoritesFilterChanged(FavoritesFilterMode value)
    {
        if (!_suppressFavoritesRebuild) RebuildFavoritesGroupsOnUi();
    }

    partial void OnFavoritesMediaFilterChanged(MediaFilterMode value)
    {
        if (!_suppressFavoritesRebuild) RebuildFavoritesGroupsOnUi();
    }

    partial void OnSelectedTagFilterChanged(string? value)
    {
        if (!_suppressFavoritesRebuild) RebuildFavoritesGroupsOnUi();
    }

    partial void OnCardWidthChanged(double value)
    {
        foreach (var g in TimelineGroups)
        {
            g.CardWidth = value;
        }
        foreach (var g in FavoritesGroups)
        {
            g.CardWidth = value;
        }
    }

    partial void OnTimelineCardHeightChanged(double value)
    {
        foreach (var g in TimelineGroups)
        {
            g.CardHeight = value;
        }
        foreach (var g in FavoritesGroups)
        {
            g.CardHeight = value;
        }
    }

    private void ApplyLoadedDisplayScalingOnUi(AppSettingsModel loadedSettings)
    {
        int normUi = UiScalingPolicy.NormalizeUiScalePercent(loadedSettings.UiScalePercent);
        int normText = UiScalingPolicy.NormalizeTextScalePercent(loadedSettings.TextScalePercent);
        loadedSettings.UiScalePercent = normUi;
        loadedSettings.TextScalePercent = normText;

        UiScalePercent = normUi;
        TextScalePercent = normText;
        TimelineCardHeight = UiScalingPolicy.ComputeTimelineCardHeight(normText);

        App.MainAppWindow?.ApplyDisplayScaling(normUi, normText);
    }

    public async Task SetUiScalePercentAsync(int rawPercent, bool showToast = false)
    {
        int normalized = UiScalingPolicy.NormalizeUiScalePercent(rawPercent);
        if (normalized == UiScalePercent && Settings.UiScalePercent == normalized)
        {
            return;
        }

        Settings.UiScalePercent = normalized;
        UiScalePercent = normalized;
        App.MainAppWindow?.ApplyDisplayScaling(UiScalePercent, TextScalePercent);

        if (showToast)
        {
            RaiseToast(Loc.Format("ToastUiScaleChangedFormat", normalized));
        }

        await Database.SaveSettingsAsync(Settings).ConfigureAwait(false);
    }

    public Task StepUiScaleAsync(int direction, bool showToast = true)
    {
        int next = UiScalingPolicy.StepUiScale(UiScalePercent, direction);
        return SetUiScalePercentAsync(next, showToast);
    }

    private CancellationTokenSource? _scaleSaveDebounceCts;

    public async Task SetTextScalePercentAsync(int rawPercent)
    {
        int normalized = UiScalingPolicy.NormalizeTextScalePercent(rawPercent);
        if (normalized == TextScalePercent && Settings.TextScalePercent == normalized)
        {
            return;
        }

        Settings.TextScalePercent = normalized;
        TextScalePercent = normalized;
        TimelineCardHeight = UiScalingPolicy.ComputeTimelineCardHeight(normalized);
        App.MainAppWindow?.ApplyDisplayScaling(UiScalePercent, TextScalePercent);

        // Debounce rapid slider drags so SQLite writes smoothly without lock contention
        var nextCts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref _scaleSaveDebounceCts, nextCts);
        prevCts?.Cancel();
        prevCts?.Dispose();
        var ct = nextCts.Token;

        try
        {
            await Task.Delay(150, ct).ConfigureAwait(false);
            await Database.SaveSettingsAsync(Settings).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public Task StepTextScaleAsync(int direction)
    {
        int next = UiScalingPolicy.StepTextScale(TextScalePercent, direction);
        return SetTextScalePercentAsync(next);
    }

    public async Task ResetDisplayScalingAsync(bool showToast = false)
    {
        var prevCts = Interlocked.Exchange(ref _scaleSaveDebounceCts, null);
        prevCts?.Cancel();
        prevCts?.Dispose();

        bool changed = UiScalePercent != UiScalingPolicy.DefaultUiScalePercent ||
                       TextScalePercent != UiScalingPolicy.DefaultTextScalePercent;

        Settings.UiScalePercent = UiScalingPolicy.DefaultUiScalePercent;
        Settings.TextScalePercent = UiScalingPolicy.DefaultTextScalePercent;
        UiScalePercent = UiScalingPolicy.DefaultUiScalePercent;
        TextScalePercent = UiScalingPolicy.DefaultTextScalePercent;
        TimelineCardHeight = UiScalingPolicy.ComputeTimelineCardHeight(UiScalingPolicy.DefaultTextScalePercent);

        App.MainAppWindow?.ApplyDisplayScaling(UiScalePercent, TextScalePercent);

        if (showToast && changed)
        {
            RaiseToast(Loc["ToastScaleReset"]);
        }

        await Database.SaveSettingsAsync(Settings).ConfigureAwait(false);
    }

    partial void OnStatusFilterChanged(TimelineFilterMode value) => RebuildFilteredGroupsOnUi();
    partial void OnMediaFilterChanged(MediaFilterMode value) => RebuildFilteredGroupsOnUi();
    partial void OnAccountFilterIdChanged(string? value) => RebuildFilteredGroupsOnUi();
    partial void OnSearchQueryChanged(string value) => RebuildFilteredGroupsOnUi();

    public void UpdateSelectionMetrics()
    {
        var selected = _masterCatalog.Where(i => i.IsSelected).ToList();
        SelectedCount = selected.Count;
        HasSelection = SelectedCount > 0;
        long bytes = selected.Sum(i => i.SizeBytes);
        SelectedSummaryText = Loc.Format("SelectedSummaryFormat", SelectedCount, UnifiedFootageItem.FormatBytes(bytes));
    }

    public void ClearSelection()
    {
        foreach (var item in _masterCatalog.Where(i => i.IsSelected))
        {
            item.IsSelected = false;
        }
        foreach (var g in TimelineGroups)
        {
            g.IsGroupSelected = false;
        }
        foreach (var g in FavoritesGroups)
        {
            g.IsGroupSelected = false;
        }
        UpdateSelectionMetrics();
    }

    public void ToggleGroupSelection(DateTimelineGroup group, bool selected)
    {
        group.IsGroupSelected = selected;
        foreach (var item in group.Items)
        {
            item.IsSelected = selected;
        }
        UpdateSelectionMetrics();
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

    public async Task CopySelectedToFolderAsync(string destinationFolder)
    {
        if (string.IsNullOrWhiteSpace(destinationFolder)) return;

        if (IsCopyRunning)
        {
            IsCopyWidgetVisible = true;
            RaiseToast(Loc["ToastCopyAlreadyRunning"]);
            return;
        }

        var selectedItems = _masterCatalog.Where(i => i.IsSelected).ToList();
        if (selectedItems.Count == 0) return;

        bool anyCloudOnly = selectedItems.Any(i =>
            (string.IsNullOrWhiteSpace(i.LocalFilePath) || !File.Exists(i.LocalFilePath)) &&
            (string.IsNullOrWhiteSpace(i.StagingFilePath) || !File.Exists(i.StagingFilePath)) &&
            !string.IsNullOrWhiteSpace(i.CloudFileId));

        if (anyCloudOnly && Accounts.Count == 0)
        {
            RaiseToast(Loc["ToastCopyConnectDriveFirst"]);
            bool allCloudOnly = selectedItems.All(i =>
                (string.IsNullOrWhiteSpace(i.LocalFilePath) || !File.Exists(i.LocalFilePath)) &&
                (string.IsNullOrWhiteSpace(i.StagingFilePath) || !File.Exists(i.StagingFilePath)));
            if (allCloudOnly)
            {
                App.MainAppWindow?.NavigateByTag("accounts");
                return;
            }
        }

        string destFull = Path.GetFullPath(destinationFolder);
        var accountsSnapshot = Accounts.ToList();
        var activeAccSnapshot = ActiveTargetAccount;

        var cts = new CancellationTokenSource();
        var prevCopyCts = Interlocked.Exchange(ref _copyCts, cts);
        prevCopyCts?.Cancel();
        prevCopyCts?.Dispose();

        long totalBatchBytes = selectedItems.Sum(i => Math.Max(0L, i.SizeBytes));
        var firstItem = selectedItems[0];

        ClearSelection();

        IsCopyRunning = true;
        IsCopyWidgetVisible = true;
        CanOpenCopyDestination = false;
        _lastCopiedHighlightFilePath = null;
        LastCopyDestinationFolder = destFull;
        HasMultipleCopyItems = selectedItems.Count > 1;
        CopyWidgetHeaderText = anyCloudOnly
            ? Loc.Format("CopyHeaderDownloadAndCopyFormat", 1, selectedItems.Count)
            : Loc.Format("CopyHeaderCopyingFormat", 1, selectedItems.Count);
        CopySpeedText = Loc["CopySpeedPreparing"];
        CurrentCopyingFileName = firstItem.FileName;
        CurrentCopyingPercentText = "0%";
        CurrentCopyingStageText = anyCloudOnly
            ? Loc["CopyStageConnectingDrive"]
            : Loc["CopyStagePreparingLocal"];
        CurrentCopyingBytesText = $"0 B / {UnifiedFootageItem.FormatBytes(firstItem.SizeBytes)}";
        CurrentCopyingDestText = Loc.Format("CopyDestFormat", destFull);
        CurrentCopyingFileProgress = 0;
        IsCurrentCopyIndeterminate = true;
        OverallCopyProgress = 0;
        OverallCopySummary = Loc.FormatFileCountAndBytes(selectedItems.Count, totalBatchBytes, UnifiedFootageItem.FormatBytes(totalBatchBytes));

        object progressLock = new();
        CopyProgressReport latestReport = default!;
        bool uiQueued = false;
        long lastDispatchTick = 0;
        int lastIndex = -1;
        string lastStage = string.Empty;

        Action<CopyProgressReport> handleReport = rep =>
        {
            bool schedule = false;
            lock (progressLock)
            {
                latestReport = rep;
                long now = Environment.TickCount64;
                bool urgent = rep.CurrentIndex != lastIndex ||
                              !string.Equals(rep.StageMessage, lastStage, StringComparison.Ordinal) ||
                              (rep.ItemTotalBytes > 0 && rep.ItemBytesProcessed >= rep.ItemTotalBytes);
                if (!uiQueued && (urgent || now - lastDispatchTick >= 120))
                {
                    uiQueued = true;
                    schedule = true;
                }
            }

            if (!schedule) return;

            RunOnUi(() =>
            {
                CopyProgressReport snap;
                lock (progressLock)
                {
                    snap = latestReport;
                    uiQueued = false;
                    lastDispatchTick = Environment.TickCount64;
                    lastIndex = snap.CurrentIndex;
                    lastStage = snap.StageMessage;
                }

                if (!IsCopyRunning) return;

                double itemPct = snap.ItemTotalBytes > 0
                    ? Math.Clamp((snap.ItemBytesProcessed * 100.0) / snap.ItemTotalBytes, 0.0, 100.0)
                    : 0.0;

                double batchPct = snap.BatchTotalBytes > 0
                    ? Math.Clamp((snap.BatchBytesProcessed * 100.0) / snap.BatchTotalBytes, 0.0, 100.0)
                    : itemPct;

                CopyWidgetHeaderText = snap.IsCloudDownload
                    ? Loc.Format("CopyHeaderDownloadAndCopyFormat", snap.CurrentIndex, snap.TotalCount)
                    : Loc.Format("CopyHeaderCopyingFormat", snap.CurrentIndex, snap.TotalCount);
                CurrentCopyingFileName = snap.FileName;
                CurrentCopyingStageText = snap.StageMessage;
                IsCurrentCopyIndeterminate = snap.IsCloudDownload && snap.ItemBytesProcessed == 0;
                CurrentCopyingFileProgress = IsCurrentCopyIndeterminate ? 0 : itemPct;
                CurrentCopyingPercentText = $"{itemPct:0.0}%";
                CurrentCopyingBytesText = $"{UnifiedFootageItem.FormatBytes(snap.ItemBytesProcessed)} / {UnifiedFootageItem.FormatBytes(snap.ItemTotalBytes)}";
                CopySpeedText = snap.SpeedBytesPerSec > 1.0
                    ? $"{UnifiedFootageItem.FormatBytes((long)snap.SpeedBytesPerSec)}/s"
                    : (snap.IsCloudDownload ? Loc["CopySpeedDownloading"] : Loc["CopySpeedCopying"]);
                OverallCopyProgress = batchPct;
                OverallCopySummary = $"{UnifiedFootageItem.FormatBytes(snap.BatchBytesProcessed)} / {UnifiedFootageItem.FormatBytes(snap.BatchTotalBytes)} ({batchPct:0.0}%)";
            });
        };

        try
        {
            var batchProgress = new InlineProgress<CopyProgressReport>(handleReport);

            var result = await Task.Run(() => CopyService.ExecuteCopyBatchAsync(
                selectedItems,
                destFull,
                item => accountsSnapshot.FirstOrDefault(a => a.AccountId == item.CloudAccountId)
                        ?? accountsSnapshot.FirstOrDefault(a => string.Equals(a.Email, item.CloudAccountEmail, StringComparison.OrdinalIgnoreCase))
                        ?? activeAccSnapshot
                        ?? accountsSnapshot.FirstOrDefault(),
                batchProgress,
                cancellationToken: cts.Token), cts.Token).ConfigureAwait(false);

            bool touchedIndexedSource = await CacheCopiedHashesAndCheckIfIndexedAsync(result).ConfigureAwait(false);
            if (touchedIndexedSource)
            {
                await ScanAllSourcesAndRebuildTimelineAsync().ConfigureAwait(false);
            }

            bool destExists = Directory.Exists(destFull);
            string? singleHighlightFile = result.Outcomes.Count == 1 && File.Exists(result.Outcomes[0].FinalFilePath)
                ? result.Outcomes[0].FinalFilePath
                : null;

            RunOnUi(() =>
            {
                _lastCopiedHighlightFilePath = singleHighlightFile;
                CanOpenCopyDestination = destExists;
                IsCopyRunning = false;
                IsCurrentCopyIndeterminate = false;
                CurrentCopyingFileProgress = 100;
                CurrentCopyingPercentText = "100%";
                OverallCopyProgress = 100;
                CopySpeedText = result.FailedCount == 0 ? Loc["StatusDone"] : Loc.Format("CopyIssuesCountFormat", result.FailedCount);

                string summaryMsg = BuildCopyResultToast(result);
                CopyWidgetHeaderText = result.FailedCount == 0
                    ? Loc.Format("CopyDoneHeaderFormat", result.SucceededCount)
                    : Loc.Format("CopyPartialHeaderFormat", result.SucceededCount, result.FailedCount);
                CurrentCopyingStageText = result.FailedCount == 0
                    ? Loc["CopyDoneStage"]
                    : result.Errors[0].ErrorMessage;
                OverallCopySummary = summaryMsg;
                RaiseToast(summaryMsg);
            });
        }
        catch (OperationCanceledException)
        {
            bool cancelDirExists = Directory.Exists(destFull);
            RunOnUi(() =>
            {
                CanOpenCopyDestination = cancelDirExists;
                IsCopyRunning = false;
                IsCurrentCopyIndeterminate = false;
                CopySpeedText = Loc["StatusCancelled"];
                CopyWidgetHeaderText = Loc["CopyCancelledHeader"];
                CurrentCopyingStageText = Loc["CopyCancelledStage"];
                RaiseToast(Loc["ToastCopyCancelled"]);
            });
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.LogError("CopyTo", ex.Message, null, $"Dest={destFull}", ex);
            bool errDirExists = Directory.Exists(destFull);
            RunOnUi(() =>
            {
                CanOpenCopyDestination = errDirExists;
                IsCopyRunning = false;
                IsCurrentCopyIndeterminate = false;
                CopySpeedText = Loc["StatusFailed"];
                CopyWidgetHeaderText = Loc["CopyFailedHeader"];
                CurrentCopyingStageText = ex.Message;
                RaiseToast(Loc.Format("ToastCopyFailedFormat", ex.Message));
            });
        }
    }

    private async Task<bool> CacheCopiedHashesAndCheckIfIndexedAsync(BatchCopyResult result)
    {
        if (result.Outcomes.Count == 0) return false;

        var watched = await Database.GetWatchedFoldersAsync().ConfigureAwait(false);
        var removableRoots = Scanner.GetDetectedRemovableDrives().Select(d => d.DriveRoot).ToList();
        bool anyInIndexedSource = false;

        foreach (var outcome in result.Outcomes)
        {
            if (!File.Exists(outcome.FinalFilePath)) continue;

            if (removableRoots.Any(r => !string.IsNullOrWhiteSpace(r) &&
                                        outcome.FinalFilePath.StartsWith(r, StringComparison.OrdinalIgnoreCase)))
            {
                anyInIndexedSource = true;
            }

            var matchedFolder = watched.FirstOrDefault(wf =>
                outcome.FinalFilePath.StartsWith(wf.FolderPath, StringComparison.OrdinalIgnoreCase));

            if (matchedFolder is not null)
            {
                anyInIndexedSource = true;
                if (!string.IsNullOrWhiteSpace(outcome.ComputedMd5))
                {
                    var fi = new FileInfo(outcome.FinalFilePath);
                    long lastWriteTicks = 0;
                    try { lastWriteTicks = fi.LastWriteTimeUtc.Ticks; } catch { }
                    string rel = Path.GetRelativePath(Path.GetFullPath(matchedFolder.FolderPath), fi.FullName)
                        .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
                    await Database.UpsertCachedMd5Async(
                        matchedFolder.FolderPath,
                        rel,
                        fi.Length,
                        lastWriteTicks,
                        outcome.ComputedMd5).ConfigureAwait(false);
                }
            }
        }

        return anyInIndexedSource;
    }

    private string BuildCopyResultToast(BatchCopyResult result)
    {
        var parts = new List<string>(3);
        if (result.CopiedLocalCount > 0)
        {
            parts.Add(Loc.Format("CopyPartLocalFormat", result.CopiedLocalCount));
        }
        if (result.DownloadedCloudCount > 0)
        {
            parts.Add(Loc.Format("CopyPartCloudFormat", result.DownloadedCloudCount));
        }
        if (result.AlreadyThereCount > 0)
        {
            parts.Add(Loc.Format("CopyPartAlreadyFormat", result.AlreadyThereCount));
        }

        string core = parts.Count > 0
            ? string.Join(", ", parts)
            : Loc["CopyNone"];

        if (result.FailedCount > 0)
        {
            return Loc.Format("CopyResultWithErrorsFormat", core, result.FailedCount, result.Errors[0].ErrorMessage);
        }

        return Loc.Format("CopyResultSuccessFormat", core, result.DestinationFolder);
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

    public void StopAllTransfersForExit()
    {
        IsQueuePaused = true;
        try { _workerCts.Cancel(); } catch { }
        try { _copyCts?.Cancel(); } catch { }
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
            var snapshotForStaging = await SnapshotRunningJobsOnUiAsync().ConfigureAwait(false);
            var stagingBatch = snapshotForStaging.Where(j => j.UseStaging && string.IsNullOrWhiteSpace(j.StagingPath)).ToList();

            if (stagingBatch.Count > 0)
            {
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

                var linkedItem = _masterCatalog.FirstOrDefault(i =>
                    string.Equals(i.LocalFilePath, execInput.SourcePath, StringComparison.OrdinalIgnoreCase));

                int displayIndex = Math.Min(_sessionCompletedJobs + 1, Math.Max(1, _sessionTotalJobs));
                int displayTotal = Math.Max(displayIndex, _sessionTotalJobs);

                try
                {
                    string fileToHash = !string.IsNullOrWhiteSpace(execInput.StagingPath) && File.Exists(execInput.StagingPath)
                        ? execInput.StagingPath
                        : execInput.SourcePath;

                    string activeMd5 = execInput.Md5Checksum;
                    if (string.IsNullOrWhiteSpace(activeMd5) && File.Exists(fileToHash))
                    {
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
                    }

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

                    Action<TransferProgressSnapshot> progressCallback = snap =>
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
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Individual active job was cancelled by user via [X] — advance immediately to the next queued job!
                    continue;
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

    public FreeUpSpacePlan CreateFreeUpSpacePlan(string? driveRoot = null)
    {
        string targetRoot = driveRoot ?? PrimarySdCard?.DriveRoot ?? string.Empty;
        return StagingService.BuildFreeUpSpacePlan(targetRoot, _masterCatalog);
    }

    public async Task<int> SyncCloudIndexForAccountAsync(
        GoogleAccountProfile account,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        CloudIndexSyncResult res = account.IsRcloneProvider
            ? await RcloneService.SyncAccountCloudIndexAsync(account, progress, ct).ConfigureAwait(false)
            : await DriveSyncService.SyncAccountCloudIndexAsync(account, progress, ct).ConfigureAwait(false);

        RunOnUi(() =>
        {
            if (!string.IsNullOrWhiteSpace(res.ResolvedEmail)) account.Email = res.ResolvedEmail;
            if (!string.IsNullOrWhiteSpace(res.ResolvedDisplayName)) account.DisplayName = res.ResolvedDisplayName;
            if (res.QuotaUsedBytes >= 0) account.QuotaUsedBytes = res.QuotaUsedBytes;
            if (res.QuotaTotalBytes >= 0) account.QuotaTotalBytes = res.QuotaTotalBytes;
            if (!string.IsNullOrWhiteSpace(res.RootFolderId)) account.RootFolderId = res.RootFolderId;
            account.IndexedClipCount = res.IndexedClipCount;
            account.LastSyncedUtc = res.SyncedUtc;
            OnPropertyChanged(nameof(ActiveTargetAccount));
            OnPropertyChanged(nameof(ActiveAccountQuotaBarVisibility));
            OnPropertyChanged(nameof(ActiveAccountPillText));
            OnPropertyChanged(nameof(ActiveAccountDisplayEmail));
            OnPropertyChanged(nameof(ActiveAccountQuotaDisplay));
            OnPropertyChanged(nameof(ActiveAccountTooltipText));
        });

        return res.IndexedClipCount;
    }

    public async Task<bool> VerifyCloudFileLiveDualProviderAsync(
        string accountId,
        string driveFileId,
        long expectedSize,
        string expectedMd5,
        CancellationToken ct = default)
    {
        var acc = Accounts.FirstOrDefault(a => a.AccountId == accountId);
        if (acc is not null && acc.IsRcloneProvider)
        {
            var matchedItem = _masterCatalog.FirstOrDefault(i => i.CloudFileId == driveFileId);
            return await RcloneService.VerifyCloudFileLiveViaRcloneAsync(
                acc,
                driveFileId,
                matchedItem?.CloudFolderPath ?? acc.RootFolderName,
                matchedItem?.FileName ?? string.Empty,
                expectedSize,
                expectedMd5,
                ct).ConfigureAwait(false);
        }

        return await DriveSyncService.VerifyFileLiveOnDriveAsync(accountId, driveFileId, expectedSize, expectedMd5, ct).ConfigureAwait(false);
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

internal static class UploadExecutionInputExtensions
{
    public static bool HasSrt(this UploadExecutionInput input) => !string.IsNullOrWhiteSpace(input.CompanionSrtPath);
}

internal sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
