using System.Collections.Specialized;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkyVault.App.Helpers;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Views;

public sealed partial class TimelinePage
{
    // Side Timeline Scrubber & On-Screen Active Date HUD synchronization state
    private readonly DispatcherTimer _onScreenHudHideTimer;
    private ScrollViewer? _timelineScrollViewer;
    private TimelineScrubberLayout _scrubberLayout = TimelineScrubberLayout.Empty;
    private DateTimelineGroup? _activeHudGroup;
    private double _lastObservedVerticalOffset;
    private bool _suppressScrollSync;
    private bool _scrubberRebuildQueued;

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

        OnScreenTimelineHud.UpdateGroup(_activeHudGroup);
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
