using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.ViewModels;

public sealed partial class MainViewModel
{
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
    private int _selectedCount;

    [ObservableProperty]
    private string _selectedSummaryText = string.Empty;

    [ObservableProperty]
    private bool _hasSelection;

    public List<UnifiedFootageItem> GetVisibleFlatItems()
    {
        return TimelineGroups.SelectMany(g => g.Items).ToList();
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

    public FreeUpSpacePlan CreateFreeUpSpacePlan(string? driveRoot = null)
    {
        string targetRoot = driveRoot ?? PrimarySdCard?.DriveRoot ?? string.Empty;
        return StagingService.BuildFreeUpSpacePlan(targetRoot, _masterCatalog);
    }
}
