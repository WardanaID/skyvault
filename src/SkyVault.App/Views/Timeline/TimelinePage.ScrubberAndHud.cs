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
    // Side Timeline Scrubber, Row-Virtualized Projection & On-Screen Active Date HUD state
    private readonly DispatcherTimer _onScreenHudHideTimer;
    private ScrollViewer? _timelineScrollViewer;
    private TimelineScrubberLayout _scrubberLayout = TimelineScrubberLayout.Empty;
    private TimelineRowProjection _rowProjection = TimelineRowProjection.Empty;
    private DateTimelineGroup? _activeHudGroup;
    private double _lastObservedVerticalOffset;
    private bool _suppressScrollSync;
    private bool _scrubberRebuildQueued;
    private bool _pendingForceRowRebuild;
    private bool _timelineRowsDirty = true;

    private void OnTimelineListViewLoaded(object sender, RoutedEventArgs e)
    {
        EnsureTimelineScrollViewerHooked();
        QueueTimelineScrubberRebuild(forceRowRebuild: true);
    }

    private void OnTimelineListViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        EnsureTimelineScrollViewerHooked();
        RebuildTimelineScrubberLayout(showFloatingIndicators: false, forceRowRebuild: false);
    }

    private void OnTimelineGroupsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _timelineRowsDirty = true;
        QueueTimelineScrubberRebuild(forceRowRebuild: true);
    }

    private void QueueTimelineScrubberRebuild(bool forceRowRebuild = false)
    {
        if (forceRowRebuild)
        {
            _pendingForceRowRebuild = true;
        }

        if (_scrubberRebuildQueued)
        {
            return;
        }

        _scrubberRebuildQueued = true;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            _scrubberRebuildQueued = false;
            bool forceRows = _pendingForceRowRebuild;
            _pendingForceRowRebuild = false;

            EnsureTimelineScrollViewerHooked();
            RebuildTimelineScrubberLayout(showFloatingIndicators: false, forceRowRebuild: forceRows);
        });
    }

    private void RebuildTimelineScrubberLayout(bool showFloatingIndicators, bool forceRowRebuild = false)
    {
        if (ViewModel.IsEmptyTimeline || ViewModel.TimelineGroups.Count == 0)
        {
            _rowProjection = TimelineRowProjection.Empty;
            _timelineRowsDirty = false;
            TimelineListView.ItemsSource = null;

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

        int desiredCols = TimelineScrubberCalculator.ComputeColumnCount(contentWidth, ViewModel.CardWidth);
        double desiredCardH = Math.Max(120.0, Math.Round(ViewModel.TimelineCardHeight));

        bool needsRowRebuild = forceRowRebuild ||
                               _timelineRowsDirty ||
                               !_rowProjection.HasRows ||
                               _rowProjection.Columns != desiredCols ||
                               Math.Abs(_rowProjection.CardHeight - desiredCardH) > 0.5;

        if (needsRowRebuild)
        {
            bool preserveAnchor = !forceRowRebuild && !_timelineRowsDirty && _rowProjection.HasRows;
            (DateOnly? anchorDate, string? anchorItemKey) = preserveAnchor
                ? CaptureTopVisibleAnchor()
                : (null, null);

            _rowProjection = TimelineRowBuilder.Build(ViewModel.TimelineGroups, desiredCols, desiredCardH);
            _timelineRowsDirty = false;
            TimelineListView.ItemsSource = _rowProjection.Rows;

            if (preserveAnchor && (anchorItemKey is not null || anchorDate.HasValue))
            {
                RestoreTopVisibleAnchor(anchorDate, anchorItemKey);
            }
        }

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

    private (DateOnly? Date, string? ItemKey) CaptureTopVisibleAnchor()
    {
        if (!_rowProjection.HasRows ||
            _timelineScrollViewer is null ||
            _timelineScrollViewer.VerticalOffset <= 24.0 ||
            TimelineListView.ItemsPanelRoot is not ItemsStackPanel stackPanel ||
            stackPanel.FirstVisibleIndex < 0)
        {
            return (null, null);
        }

        int firstIdx = Math.Clamp(stackPanel.FirstVisibleIndex, 0, _rowProjection.Rows.Count - 1);
        var row = _rowProjection.Rows[firstIdx];
        string? firstKey = row.Items.Count > 0 ? row.Items[0].UniqueKey : null;
        return (row.Group.Date, firstKey);
    }

    private void RestoreTopVisibleAnchor(DateOnly? anchorDate, string? anchorItemKey)
    {
        if (!_rowProjection.HasRows) return;

        TimelineRowEntry? match = null;
        if (!string.IsNullOrWhiteSpace(anchorItemKey))
        {
            for (int i = 0; i < _rowProjection.Rows.Count; i++)
            {
                var r = _rowProjection.Rows[i];
                for (int k = 0; k < r.Items.Count; k++)
                {
                    if (string.Equals(r.Items[k].UniqueKey, anchorItemKey, StringComparison.Ordinal))
                    {
                        match = r;
                        break;
                    }
                }
                if (match is not null) break;
            }
        }

        if (match is null && anchorDate.HasValue)
        {
            for (int i = 0; i < _rowProjection.Rows.Count; i++)
            {
                if (_rowProjection.Rows[i].Group.Date == anchorDate.Value)
                {
                    match = _rowProjection.Rows[i];
                    break;
                }
            }
        }

        if (match is not null)
        {
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (_rowProjection.HasRows)
                {
                    TimelineListView.ScrollIntoView(match, ScrollIntoViewAlignment.Leading);
                }
            });
        }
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
