using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Views;

public sealed partial class TimelinePage
{
    private bool _virtualizedAlignQueued;
    private int _pendingVirtualizedTargetIndex = -1;
    private double _pendingVirtualizedDesiredTopPx;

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
}
