using System.Collections.Specialized;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.App.ViewModels;
using SkyVault.App.Views.Dialogs;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using WinRT.Interop;

namespace SkyVault.App.Views;

public sealed partial class TimelinePage : Page
{
    public MainViewModel ViewModel => App.ViewModel;
    private readonly Dictionary<string, UIElement> _cardElementByUniqueKey = new(StringComparer.Ordinal);

    // Lightweight single-card active hover frame cycler (0 idle CPU/RAM when not hovering a video card)
    private readonly DispatcherTimer _hoverFrameTimer;
    private readonly bool _isPageConstructed;
    private UnifiedFootageItem? _hoveredItem;
    private CancellationTokenSource? _hoverCts;
    private string[]? _activeHoverFrames;
    private int _hoverFrameIndex;

    // Side Timeline Scrubber & On-Screen Active Date HUD synchronization state
    private readonly DispatcherTimer _onScreenHudHideTimer;
    private ScrollViewer? _timelineScrollViewer;
    private TimelineScrubberLayout _scrubberLayout = TimelineScrubberLayout.Empty;
    private DateTimelineGroup? _activeHudGroup;
    private double _lastObservedVerticalOffset;
    private bool _suppressScrollSync;
    private bool _scrubberRebuildQueued;
    private bool _virtualizedAlignQueued;
    private int _pendingVirtualizedTargetIndex = -1;
    private double _pendingVirtualizedDesiredTopPx;

    public TimelinePage()
    {
        _hoverFrameTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        _hoverFrameTimer.Tick += OnHoverFrameTimerTick;

        _onScreenHudHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1350) };
        _onScreenHudHideTimer.Tick += OnScreenHudHideTimerTick;

        InitializeComponent();
        _isPageConstructed = true;

        TimelineScrubber.ScrubStarted += OnScrubberScrubStarted;
        TimelineScrubber.ScrubRequested += OnScrubberScrubRequested;
        TimelineScrubber.ScrubCompleted += OnScrubberScrubCompleted;
        TimelineScrubber.WheelScrollRequested += OnScrubberWheelScrollRequested;

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    private bool _suppressFilterEvents;

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is not null)
        {
            App.MainAppWindow.Activated -= OnHostWindowActivated;
            App.MainAppWindow.Activated += OnHostWindowActivated;
        }

        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.TimelineGroups.CollectionChanged -= OnTimelineGroupsCollectionChanged;
        ViewModel.TimelineGroups.CollectionChanged += OnTimelineGroupsCollectionChanged;
        ViewModel.Loc.PropertyChanged -= OnLocalizationPropertyChanged;
        ViewModel.Loc.PropertyChanged += OnLocalizationPropertyChanged;
        CompositionMotionHelper.SyncFloatingImmediate(FloatingSelectionBar, ViewModel.HasSelection);
        CompositionMotionHelper.SyncFloatingImmediate(OnScreenTimelineHud, false);

        TimelineScrubber.SetTooltipText(ViewModel.Loc.TimelineScrubberTooltip);
        RefreshMediaTypeComboLabels();
        PopulateAccountFilterDropdown();
        EnsureTimelineScrollViewerHooked();
        QueueTimelineScrubberRebuild();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is not null)
        {
            App.MainAppWindow.Activated -= OnHostWindowActivated;
        }
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.TimelineGroups.CollectionChanged -= OnTimelineGroupsCollectionChanged;
        ViewModel.Loc.PropertyChanged -= OnLocalizationPropertyChanged;
        UnhookTimelineScrollViewer();
        DetachActiveHudGroup();
        _onScreenHudHideTimer.Stop();
        StopActiveHoverPreview();
    }

    private void OnLocalizationPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        ViewModel.RunOnUi(() =>
        {
            TimelineScrubber.SetTooltipText(ViewModel.Loc.TimelineScrubberTooltip);
            RefreshMediaTypeComboLabels();
            PopulateAccountFilterDropdown();
            QueueTimelineScrubberRebuild();
        });
    }

    private void RefreshMediaTypeComboLabels()
    {
        _suppressFilterEvents = true;
        try
        {
            int savedIdx = ViewModel.MediaFilter switch
            {
                MediaFilterMode.VideosOnly => 1,
                MediaFilterMode.PhotosAndRawOnly => 2,
                _ => 0
            };

            MediaAllItem.Content = ViewModel.Loc.MediaAll;
            MediaVideoItem.Content = ViewModel.Loc.MediaVideo;
            MediaPhotoItem.Content = ViewModel.Loc.MediaPhoto;

            MediaTypeCombo.SelectedIndex = -1;
            MediaTypeCombo.SelectedIndex = savedIdx;
        }
        finally
        {
            _suppressFilterEvents = false;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.HasSelection))
        {
            ViewModel.RunOnUi(() =>
            {
                CompositionMotionHelper.SetFloatingVisibleAnimated(
                    FloatingSelectionBar,
                    ViewModel.HasSelection,
                    offsetX: 0f,
                    offsetY: 22f,
                    hiddenScale: 0.95f,
                    enterDurationMs: 225,
                    exitDurationMs: 160);
            });
        }
        else if (e.PropertyName is nameof(MainViewModel.CardWidth)
                 or nameof(MainViewModel.TimelineCardHeight)
                 or nameof(MainViewModel.UiScalePercent)
                 or nameof(MainViewModel.IsEmptyTimeline))
        {
            ViewModel.RunOnUi(QueueTimelineScrubberRebuild);
        }
    }

    private void OnHostWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            StopActiveHoverPreview();
        }
    }

    private void PopulateAccountFilterDropdown()
    {
        _suppressFilterEvents = true;
        try
        {
            string? currentAccId = ViewModel.AccountFilterId;
            AccountFilterCombo.Items.Clear();
            AccountFilterCombo.Items.Add(new ComboBoxItem { Content = ViewModel.Loc.AccountAll, Tag = "" });

            int selectedIdx = 0;
            for (int i = 0; i < ViewModel.Accounts.Count; i++)
            {
                var acc = ViewModel.Accounts[i];
                AccountFilterCombo.Items.Add(new ComboBoxItem { Content = acc.Email, Tag = acc.AccountId });
                if (!string.IsNullOrWhiteSpace(currentAccId) &&
                    string.Equals(acc.AccountId, currentAccId, StringComparison.Ordinal))
                {
                    selectedIdx = i + 1;
                }
            }
            AccountFilterCombo.SelectedIndex = selectedIdx;
        }
        finally
        {
            _suppressFilterEvents = false;
        }
    }

    private void OnStatusFilterChecked(object sender, RoutedEventArgs e)
    {
        if (!_isPageConstructed || sender is not RadioButton rb || rb.Tag is not string tag) return;
        StopActiveHoverPreview();
        ViewModel.StatusFilter = tag switch
        {
            "PendingUpload" => TimelineFilterMode.PendingUpload,
            "SyncedCloud" => TimelineFilterMode.SyncedCloud,
            "OnSdCard" => TimelineFilterMode.OnSdCard,
            _ => TimelineFilterMode.All
        };
    }

    private void OnMediaTypeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isPageConstructed || _suppressFilterEvents || MediaTypeCombo is null) return;
        StopActiveHoverPreview();
        ViewModel.MediaFilter = MediaTypeCombo.SelectedIndex switch
        {
            1 => MediaFilterMode.VideosOnly,
            2 => MediaFilterMode.PhotosAndRawOnly,
            _ => MediaFilterMode.AllMedia
        };
    }

    private void OnAccountFilterSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isPageConstructed || _suppressFilterEvents) return;
        if (AccountFilterCombo?.SelectedItem is ComboBoxItem cbi && cbi.Tag is string accountId)
        {
            StopActiveHoverPreview();
            ViewModel.AccountFilterId = string.IsNullOrWhiteSpace(accountId) ? null : accountId;
        }
    }

    private void OnFootageCardLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border border && border.Tag is UnifiedFootageItem item)
        {
            _cardElementByUniqueKey[item.UniqueKey] = border;
            if (UiScalingService.Instance.ShouldApplyTextScale)
            {
                UiScalingService.Instance.ApplyTextScaleToSubtree(border);
            }
        }
    }

    private async void OnCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement el)
        {
            CompositionMotionHelper.AnimateCardScale(el, 1.022f);
        }

        if (sender is Border { Tag: UnifiedFootageItem item } && item.IsVideo)
        {
            await StartHoverPreviewAsync(item);
        }
    }

    private void OnCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement el)
        {
            CompositionMotionHelper.AnimateCardScale(el, 1.0f);
        }

        if (sender is Border { Tag: UnifiedFootageItem item } && ReferenceEquals(_hoveredItem, item))
        {
            StopActiveHoverPreview();
        }
    }

    private async Task StartHoverPreviewAsync(UnifiedFootageItem item)
    {
        StopActiveHoverPreview();
        _hoveredItem = item;

        var cts = new CancellationTokenSource();
        _hoverCts = cts;
        var ct = cts.Token;

        try
        {
            // 180ms debounce: fast mouse movements / scrolling trigger ZERO disk or network activity
            await Task.Delay(180, ct);

            string[]? frames = ViewModel.HoverPreview.TryGetCachedFrames(item);
            if (frames is null)
            {
                var cloudAcc = ViewModel.Accounts.FirstOrDefault(a => a.AccountId == item.CloudAccountId)
                               ?? ViewModel.Accounts.FirstOrDefault(a => string.Equals(a.Email, item.CloudAccountEmail, StringComparison.OrdinalIgnoreCase))
                               ?? ViewModel.ActiveTargetAccount;

                frames = await Task.Run(
                    () => ViewModel.HoverPreview.GetOrGenerateHoverFramesAsync(item, ViewModel.CloudStreams, cloudAcc, ct),
                    ct);
            }

            if (ct.IsCancellationRequested || !ReferenceEquals(_hoveredItem, item) || frames is not { Length: > 0 })
            {
                return;
            }

            // If static poster thumbnail was still missing, permanently populate it from hover frame!
            if (string.IsNullOrWhiteSpace(item.ThumbnailPath))
            {
                string bestPoster = frames.Length > 1 ? frames[1] : frames[0];
                item.ThumbnailPath = bestPoster;
                if (!string.IsNullOrWhiteSpace(item.CloudFileId))
                {
                    _ = Task.Run(() => ViewModel.Database.UpdateCloudFileThumbnailPathAsync(item.CloudFileId!, bestPoster));
                }
            }

            _activeHoverFrames = frames;
            _hoverFrameIndex = 0;
            ApplyCurrentHoverFrame();
            _hoverFrameTimer.Start();
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void OnHoverFrameTimerTick(object? sender, object e)
    {
        if (_hoveredItem is null || _activeHoverFrames is not { Length: > 0 })
        {
            StopActiveHoverPreview();
            return;
        }

        _hoverFrameIndex = (_hoverFrameIndex + 1) % _activeHoverFrames.Length;
        ApplyCurrentHoverFrame();
    }

    private void ApplyCurrentHoverFrame()
    {
        if (_hoveredItem is null || _activeHoverFrames is not { Length: > 0 }) return;
        _hoveredItem.ActiveHoverFramePath = _activeHoverFrames[_hoverFrameIndex];
        _hoveredItem.HoverScrubPercent = ((_hoverFrameIndex + 1) * 100.0) / _activeHoverFrames.Length;
    }

    private void StopActiveHoverPreview()
    {
        _hoverFrameTimer?.Stop();

        var prevCts = Interlocked.Exchange(ref _hoverCts, null);
        prevCts?.Cancel();
        prevCts?.Dispose();

        if (_hoveredItem is not null)
        {
            _hoveredItem.ActiveHoverFramePath = null;
            _hoveredItem.HoverScrubPercent = 0;
            _hoveredItem = null;
        }
        _activeHoverFrames = null;
        _hoverFrameIndex = 0;
    }

    private void OnCardCheckBoxTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
    }

    private void OnCardTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is Border border && border.Tag is UnifiedFootageItem item)
        {
            StopActiveHoverPreview();
            App.MainAppWindow?.OpenMediaViewer(item, border);
        }
    }

    private void OnGroupSelectClicked(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && cb.Tag is DateTimelineGroup grp)
        {
            ViewModel.ToggleGroupSelection(grp, cb.IsChecked == true);
        }
    }

    private void OnClearSelectionClicked(object sender, RoutedEventArgs e) => ViewModel.ClearSelection();

    private async void OnSyncAllNewClicked(object sender, RoutedEventArgs e)
    {
        await ViewModel.EnqueueAllPendingOnDriveAsync(ViewModel.PrimarySdCard?.DriveRoot, quickOffload: false);
    }

    private async void OnQuickOffloadAllClicked(object sender, RoutedEventArgs e)
    {
        await ViewModel.EnqueueAllPendingOnDriveAsync(ViewModel.PrimarySdCard?.DriveRoot, quickOffload: true);
    }

    private async void OnUploadSelectedClicked(object sender, RoutedEventArgs e)
    {
        await ViewModel.EnqueueSelectedAsync(quickOffload: false);
    }

    private async void OnOffloadSelectedClicked(object sender, RoutedEventArgs e)
    {
        await ViewModel.EnqueueSelectedAsync(quickOffload: true);
    }

    private async void OnCopySelectedClicked(object sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is null) return;
        IntPtr hwnd = WindowNative.GetWindowHandle(App.MainAppWindow);
        string? destFolder = NativeFileDialogs.PickFolder(hwnd, ViewModel.Loc.CopyToDialogTitle);
        if (string.IsNullOrWhiteSpace(destFolder)) return;

        await ViewModel.CopySelectedToFolderAsync(destFolder);
    }

    private async void OnFreeUpSpaceClicked(object sender, RoutedEventArgs e)
    {
        var plan = ViewModel.CreateFreeUpSpacePlan();
        var dialog = new FreeUpSpaceDialog(ViewModel, plan)
        {
            XamlRoot = XamlRoot
        };
        UiScalingService.Instance.ApplyToDialog(dialog);
        await dialog.ShowAsync();
    }

    private void OnGoToAccountsClicked(object sender, RoutedEventArgs e) => App.MainAppWindow?.NavigateByTag("accounts");

    private async void OnQuickAddLocalFolderClicked(object sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is null) return;
        IntPtr hwnd = WindowNative.GetWindowHandle(App.MainAppWindow);
        string? folder = NativeFileDialogs.PickFolder(hwnd, ViewModel.Loc["PickLocalFootageFolderTitle"]);
        if (string.IsNullOrWhiteSpace(folder)) return;

        await Task.Run(() => ViewModel.Database.AddWatchedFolderAsync(folder));
        _ = Task.Run(ViewModel.ScanAllSourcesAndRebuildTimelineAsync);
    }

    // =========================================================================
    // Timeline Side Scrubber & On-Screen Active Date HUD Synchronization
    // =========================================================================

    private void OnTimelineListViewLoaded(object sender, RoutedEventArgs e)
    {
        EnsureTimelineScrollViewerHooked();
        QueueTimelineScrubberRebuild();
    }

    private void OnTimelineListViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        EnsureTimelineScrollViewerHooked();
        RebuildTimelineScrubberLayout(showFloatingIndicators: false);
    }

    private void OnTimelineGroupsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        QueueTimelineScrubberRebuild();
    }

    private void QueueTimelineScrubberRebuild()
    {
        if (_scrubberRebuildQueued)
        {
            return;
        }

        _scrubberRebuildQueued = true;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            _scrubberRebuildQueued = false;
            EnsureTimelineScrollViewerHooked();
            RebuildTimelineScrubberLayout(showFloatingIndicators: false);
        });
    }

    private void RebuildTimelineScrubberLayout(bool showFloatingIndicators)
    {
        if (ViewModel.IsEmptyTimeline || ViewModel.TimelineGroups.Count == 0)
        {
            _scrubberLayout = TimelineScrubberLayout.Empty;
            TimelineScrubber.ApplyLayout(_scrubberLayout, ViewModel.Loc.LanguageCode);
            DetachActiveHudGroup();
            _onScreenHudHideTimer.Stop();
            CompositionMotionHelper.SetFloatingVisibleAnimated(OnScreenTimelineHud, false, offsetY: -12f);
            return;
        }

        double listHorizontalPad = TimelineListView.Padding.Left + TimelineListView.Padding.Right;
        double contentWidth = Math.Max(180.0, TimelineListView.ActualWidth - listHorizontalPad);
        double trackHeight = TimelineScrubber.ActualHeight > 60.0
            ? TimelineScrubber.UsableTrackHeight
            : Math.Max(60.0, TimelineListView.ActualHeight - 46.0);

        _scrubberLayout = TimelineScrubberCalculator.BuildLayout(
            ViewModel.TimelineGroups,
            contentWidth,
            ViewModel.CardWidth,
            trackHeight,
            ViewModel.Loc.LanguageCode,
            ViewModel.TimelineCardHeight);

        TimelineScrubber.ApplyLayout(_scrubberLayout, ViewModel.Loc.LanguageCode);
        SyncScrubberFromCurrentViewport(showFloatingIndicators);
    }

    private void EnsureTimelineScrollViewerHooked()
    {
        if (_timelineScrollViewer is not null)
        {
            return;
        }

        var sv = FindDescendantScrollViewer(TimelineListView);
        if (sv is not null)
        {
            _timelineScrollViewer = sv;
            _lastObservedVerticalOffset = sv.VerticalOffset;
            sv.ViewChanged += OnTimelineScrollViewerViewChanged;
        }
    }

    private void UnhookTimelineScrollViewer()
    {
        if (_timelineScrollViewer is not null)
        {
            _timelineScrollViewer.ViewChanged -= OnTimelineScrollViewerViewChanged;
            _timelineScrollViewer = null;
        }
    }

    private static ScrollViewer? FindDescendantScrollViewer(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv)
            {
                return sv;
            }

            var nested = FindDescendantScrollViewer(child);
            if (nested is not null)
            {
                return nested;
            }
        }
        return null;
    }

    private void OnTimelineScrollViewerViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_timelineScrollViewer is null || _suppressScrollSync || TimelineScrubber.IsScrubbing)
        {
            return;
        }

        double currentOffset = _timelineScrollViewer.VerticalOffset;
        bool userScrolledVertically = Math.Abs(currentOffset - _lastObservedVerticalOffset) >= 0.5;
        _lastObservedVerticalOffset = currentOffset;

        SyncScrubberFromCurrentViewport(showFloatingIndicators: userScrolledVertically);
    }

    private void SyncScrubberFromCurrentViewport(bool showFloatingIndicators)
    {
        if (!_scrubberLayout.HasGroups || ViewModel.TimelineGroups.Count == 0)
        {
            return;
        }

        var (groupIndex, normalizedRatio) = MeasureViewportGroupAndRatio();
        var group = ViewModel.TimelineGroups[Math.Clamp(groupIndex, 0, ViewModel.TimelineGroups.Count - 1)];

        string badgeText = TimelineScrubberCalculator.FormatSliderBadgeText(
            group.Date,
            ViewModel.Loc.LanguageCode,
            includeDay: true);

        TimelineScrubber.UpdateFromViewportScroll(normalizedRatio, badgeText, showFloatingBadge: showFloatingIndicators);

        if (showFloatingIndicators)
        {
            UpdateOnScreenTimelineHud(group, showAnimated: true, restartHideTimer: true);
        }
        else if (_activeHudGroup is null)
        {
            BindHudGroupText(group);
        }
    }

    private (int GroupIndex, double NormalizedRatio) MeasureViewportGroupAndRatio()
    {
        int groupCount = ViewModel.TimelineGroups.Count;
        if (groupCount <= 0)
        {
            return (0, 0.0);
        }

        if (_timelineScrollViewer is null || _timelineScrollViewer.ScrollableHeight <= 0.5)
        {
            return (0, 0.0);
        }

        double rawScrollFraction = Math.Clamp(
            _timelineScrollViewer.VerticalOffset / _timelineScrollViewer.ScrollableHeight,
            0.0,
            1.0);

        if (rawScrollFraction <= 0.001)
        {
            return (0, 0.0);
        }

        if (rawScrollFraction >= 0.999)
        {
            return (groupCount - 1, 1.0);
        }

        double viewportH = Math.Max(1.0, TimelineListView.ActualHeight);
        double focusY = Math.Clamp(rawScrollFraction * viewportH, 4.0, Math.Max(4.0, viewportH - 4.0));

        if (TimelineListView.ItemsPanelRoot is ItemsStackPanel stackPanel &&
            stackPanel.FirstVisibleIndex >= 0 &&
            stackPanel.LastVisibleIndex >= stackPanel.FirstVisibleIndex)
        {
            int first = Math.Max(0, stackPanel.FirstVisibleIndex);
            int last = Math.Min(groupCount - 1, stackPanel.LastVisibleIndex);

            int bestIdx = first;
            double bestDistance = double.PositiveInfinity;
            double matchedIntraFraction = 0.0;

            for (int i = first; i <= last; i++)
            {
                if (TimelineListView.ContainerFromIndex(i) is not FrameworkElement container)
                {
                    continue;
                }

                double topY = container.TransformToVisual(TimelineListView).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                double spanH = Math.Max(1.0, container.ActualHeight + TimelineScrubberCalculator.GroupItemBottomMargin);
                double bottomY = topY + spanH;

                if (focusY >= topY && focusY <= bottomY)
                {
                    bestIdx = i;
                    matchedIntraFraction = Math.Clamp((focusY - topY) / spanH, 0.0, 1.0);
                    bestDistance = 0.0;
                    break;
                }

                double dist = focusY < topY ? (topY - focusY) : (focusY - bottomY);
                if (dist < bestDistance)
                {
                    bestDistance = dist;
                    bestIdx = i;
                    matchedIntraFraction = focusY < topY ? 0.0 : 1.0;
                }
            }

            double exactRatio = TimelineScrubberCalculator.ComputeNormalizedRatioForGroupOffset(
                _scrubberLayout,
                bestIdx,
                matchedIntraFraction);

            return (bestIdx, exactRatio);
        }

        var fallback = TimelineScrubberCalculator.ResolveAtRatio(_scrubberLayout, rawScrollFraction);
        return (Math.Clamp(fallback.GroupIndex, 0, groupCount - 1), rawScrollFraction);
    }

    private void OnScrubberScrubStarted(object? sender, double ratio)
    {
        StopActiveHoverPreview();
        _onScreenHudHideTimer.Stop();
    }

    private void OnScrubberScrubRequested(object? sender, double ratio)
    {
        if (!_scrubberLayout.HasGroups || ViewModel.TimelineGroups.Count == 0)
        {
            return;
        }

        var target = TimelineScrubberCalculator.ResolveAtRatio(_scrubberLayout, ratio);
        int idx = Math.Clamp(target.GroupIndex, 0, ViewModel.TimelineGroups.Count - 1);
        var group = ViewModel.TimelineGroups[idx];

        string badgeText = TimelineScrubberCalculator.FormatSliderBadgeText(
            group.Date,
            ViewModel.Loc.LanguageCode,
            includeDay: true);
        TimelineScrubber.SetActiveBadgeText(badgeText);

        UpdateOnScreenTimelineHud(group, showAnimated: true, restartHideTimer: !TimelineScrubber.IsScrubbing);
        ScrollTimelineListToTarget(target, group);
    }

    private void OnScrubberScrubCompleted(object? sender, EventArgs e)
    {
        if (_timelineScrollViewer is not null)
        {
            _lastObservedVerticalOffset = _timelineScrollViewer.VerticalOffset;
        }
        RestartOnScreenHudHideTimer();
    }

    private void OnScrubberWheelScrollRequested(object? sender, int wheelDelta)
    {
        EnsureTimelineScrollViewerHooked();
        if (_timelineScrollViewer is null || _timelineScrollViewer.ScrollableHeight <= 0.5)
        {
            return;
        }

        double stepPx = -(wheelDelta / 120.0) * 148.0;
        double targetOffset = Math.Clamp(
            _timelineScrollViewer.VerticalOffset + stepPx,
            0.0,
            _timelineScrollViewer.ScrollableHeight);

        _timelineScrollViewer.ChangeView(null, targetOffset, null, disableAnimation: false);
    }

    private void ScrollTimelineListToTarget(TimelineScrubTarget target, DateTimelineGroup group)
    {
        EnsureTimelineScrollViewerHooked();
        _suppressScrollSync = true;
        try
        {
            if (target.NormalizedRatio <= 0.001)
            {
                _pendingVirtualizedTargetIndex = -1;
                if (_timelineScrollViewer is not null)
                {
                    _timelineScrollViewer.ChangeView(null, 0.0, null, disableAnimation: true);
                }
                else
                {
                    TimelineListView.ScrollIntoView(ViewModel.TimelineGroups[0], ScrollIntoViewAlignment.Leading);
                }
                return;
            }

            if (target.NormalizedRatio >= 0.999)
            {
                _pendingVirtualizedTargetIndex = -1;
                int lastIdx = ViewModel.TimelineGroups.Count - 1;
                if (TimelineListView.ContainerFromIndex(lastIdx) is null)
                {
                    TimelineListView.ScrollIntoView(ViewModel.TimelineGroups[lastIdx], ScrollIntoViewAlignment.Default);
                }
                if (_timelineScrollViewer is not null && _timelineScrollViewer.ScrollableHeight > 0)
                {
                    _timelineScrollViewer.ChangeView(null, _timelineScrollViewer.ScrollableHeight, null, disableAnimation: true);
                }
                return;
            }

            double viewportH = TimelineListView.ActualHeight > 0 ? TimelineListView.ActualHeight : 600.0;
            double focusY = target.NormalizedRatio * viewportH;
            double desiredTopInViewport = focusY - target.IntraGroupOffsetPx;

            if (TimelineListView.ContainerFromIndex(target.GroupIndex) is UIElement realizedContainer &&
                _timelineScrollViewer is not null)
            {
                _pendingVirtualizedTargetIndex = -1;
                double currentTop = realizedContainer
                    .TransformToVisual(TimelineListView)
                    .TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                double delta = currentTop - desiredTopInViewport;

                if (Math.Abs(delta) > 0.5)
                {
                    double nextOffset = Math.Clamp(
                        _timelineScrollViewer.VerticalOffset + delta,
                        0.0,
                        _timelineScrollViewer.ScrollableHeight);
                    _timelineScrollViewer.ChangeView(null, nextOffset, null, disableAnimation: true);
                }
            }
            else
            {
                _pendingVirtualizedTargetIndex = target.GroupIndex;
                _pendingVirtualizedDesiredTopPx = desiredTopInViewport;
                TimelineListView.ScrollIntoView(group, ScrollIntoViewAlignment.Leading);
                QueuePendingVirtualizedAlignment();
            }
        }
        finally
        {
            if (_timelineScrollViewer is not null)
            {
                _lastObservedVerticalOffset = _timelineScrollViewer.VerticalOffset;
            }
            _suppressScrollSync = false;
        }
    }

    private void QueuePendingVirtualizedAlignment()
    {
        if (_virtualizedAlignQueued)
        {
            return;
        }

        _virtualizedAlignQueued = true;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _virtualizedAlignQueued = false;
            if (_pendingVirtualizedTargetIndex < 0 ||
                _pendingVirtualizedTargetIndex >= ViewModel.TimelineGroups.Count ||
                _timelineScrollViewer is null)
            {
                return;
            }

            int idx = _pendingVirtualizedTargetIndex;
            double desiredTop = _pendingVirtualizedDesiredTopPx;
            _pendingVirtualizedTargetIndex = -1;

            if (TimelineListView.ContainerFromIndex(idx) is not UIElement container)
            {
                return;
            }

            _suppressScrollSync = true;
            try
            {
                double currentTop = container
                    .TransformToVisual(TimelineListView)
                    .TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                double delta = currentTop - desiredTop;
                if (Math.Abs(delta) > 0.5)
                {
                    double nextOffset = Math.Clamp(
                        _timelineScrollViewer.VerticalOffset + delta,
                        0.0,
                        _timelineScrollViewer.ScrollableHeight);
                    _timelineScrollViewer.ChangeView(null, nextOffset, null, disableAnimation: true);
                }
                _lastObservedVerticalOffset = _timelineScrollViewer.VerticalOffset;
            }
            finally
            {
                _suppressScrollSync = false;
            }
        });
    }

    private void UpdateOnScreenTimelineHud(DateTimelineGroup group, bool showAnimated, bool restartHideTimer)
    {
        BindHudGroupText(group);

        if (showAnimated)
        {
            CompositionMotionHelper.SetFloatingVisibleAnimated(
                OnScreenTimelineHud,
                shouldShow: true,
                offsetX: 0f,
                offsetY: -14f,
                hiddenScale: 0.96f,
                enterDurationMs: 175,
                exitDurationMs: 155);
        }

        if (restartHideTimer)
        {
            RestartOnScreenHudHideTimer();
        }
    }

    private void BindHudGroupText(DateTimelineGroup group)
    {
        if (!ReferenceEquals(_activeHudGroup, group))
        {
            DetachActiveHudGroup();
            _activeHudGroup = group;
            _activeHudGroup.PropertyChanged += OnActiveHudGroupPropertyChanged;
        }

        RefreshActiveHudTextFields();
    }

    private void DetachActiveHudGroup()
    {
        if (_activeHudGroup is not null)
        {
            _activeHudGroup.PropertyChanged -= OnActiveHudGroupPropertyChanged;
            _activeHudGroup = null;
        }
    }

    private void OnActiveHudGroupPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DateTimelineGroup.LocationSummary)
            or nameof(DateTimelineGroup.HasLocation)
            or nameof(DateTimelineGroup.ClipCountText))
        {
            ViewModel.RunOnUi(RefreshActiveHudTextFields);
        }
    }

    private void RefreshActiveHudTextFields()
    {
        if (_activeHudGroup is null)
        {
            return;
        }

        OnScreenDateText.Text = _activeHudGroup.DateHeader;
        OnScreenClipCountText.Text = _activeHudGroup.ClipCountText;

        if (_activeHudGroup.HasLocation)
        {
            OnScreenLocationText.Text = _activeHudGroup.LocationSummary;
            OnScreenLocationPanel.Visibility = Visibility.Visible;
        }
        else
        {
            OnScreenLocationText.Text = string.Empty;
            OnScreenLocationPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void RestartOnScreenHudHideTimer()
    {
        _onScreenHudHideTimer.Stop();
        if (!TimelineScrubber.IsScrubbing)
        {
            _onScreenHudHideTimer.Start();
        }
    }

    private void OnScreenHudHideTimerTick(object? sender, object e)
    {
        _onScreenHudHideTimer.Stop();
        if (!TimelineScrubber.IsScrubbing)
        {
            CompositionMotionHelper.SetFloatingVisibleAnimated(
                OnScreenTimelineHud,
                shouldShow: false,
                offsetX: 0f,
                offsetY: -12f,
                hiddenScale: 0.96f,
                enterDurationMs: 175,
                exitDurationMs: 160);
        }
    }
}
