using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Views;

public sealed partial class TimelinePage
{
    private bool _virtualizedAlignQueued;
    private int _pendingVirtualizedTargetRowIndex = -1;
    private double _pendingVirtualizedDesiredTopPx;

    private (int GroupIndex, double NormalizedRatio) MeasureViewportGroupAndRatio()
    {
        int groupCount = ViewModel.TimelineGroups.Count;
        if (groupCount <= 0 || !_rowProjection.HasRows)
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
            int rowCount = _rowProjection.Rows.Count;
            int first = Math.Clamp(stackPanel.FirstVisibleIndex, 0, rowCount - 1);
            int last = Math.Clamp(stackPanel.LastVisibleIndex, first, rowCount - 1);

            int bestRowIdx = first;
            double bestDistance = double.PositiveInfinity;
            double matchedFractionWithinRow = 0.0;

            for (int r = first; r <= last; r++)
            {
                if (TimelineListView.ContainerFromIndex(r) is not FrameworkElement container)
                {
                    continue;
                }

                double topY = container.TransformToVisual(TimelineListView).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                double spanH = Math.Max(1.0, container.ActualHeight);
                double bottomY = topY + spanH;

                if (focusY >= topY && focusY <= bottomY)
                {
                    bestRowIdx = r;
                    matchedFractionWithinRow = Math.Clamp((focusY - topY) / spanH, 0.0, 1.0);
                    bestDistance = 0.0;
                    break;
                }

                double dist = focusY < topY ? (topY - focusY) : (focusY - bottomY);
                if (dist < bestDistance)
                {
                    bestDistance = dist;
                    bestRowIdx = r;
                    matchedFractionWithinRow = focusY < topY ? 0.0 : 1.0;
                }
            }

            var matchedRow = _rowProjection.Rows[bestRowIdx];
            int groupIdx = Math.Clamp(matchedRow.GroupIndex, 0, groupCount - 1);
            double groupHeightPx = groupIdx < _scrubberLayout.GroupSpans.Count
                ? _scrubberLayout.GroupSpans[groupIdx].HeightPx
                : TimelineScrubberCalculator.ComputeGroupHeight(matchedRow.Group.Items.Count, _rowProjection.Columns, _rowProjection.CardHeight);

            double intraGroupFraction = TimelineRowBuilder.ComputeIntraGroupFractionForRow(
                matchedRow,
                matchedFractionWithinRow,
                groupHeightPx);

            double exactRatio = TimelineScrubberCalculator.ComputeNormalizedRatioForGroupOffset(
                _scrubberLayout,
                groupIdx,
                intraGroupFraction);

            return (groupIdx, exactRatio);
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
        if (!_scrubberLayout.HasGroups || !_rowProjection.HasRows || ViewModel.TimelineGroups.Count == 0)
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
        ScrollTimelineListToTarget(target);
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

    private void ScrollTimelineListToTarget(TimelineScrubTarget target)
    {
        EnsureTimelineScrollViewerHooked();
        if (!_rowProjection.HasRows) return;

        _suppressScrollSync = true;
        try
        {
            if (target.NormalizedRatio <= 0.001)
            {
                _pendingVirtualizedTargetRowIndex = -1;
                if (_timelineScrollViewer is not null)
                {
                    _timelineScrollViewer.ChangeView(null, 0.0, null, disableAnimation: true);
                }
                else
                {
                    TimelineListView.ScrollIntoView(_rowProjection.Rows[0], ScrollIntoViewAlignment.Leading);
                }
                return;
            }

            if (target.NormalizedRatio >= 0.999)
            {
                _pendingVirtualizedTargetRowIndex = -1;
                int lastRowIdx = _rowProjection.Rows.Count - 1;
                if (TimelineListView.ContainerFromIndex(lastRowIdx) is null)
                {
                    TimelineListView.ScrollIntoView(_rowProjection.Rows[lastRowIdx], ScrollIntoViewAlignment.Default);
                }
                if (_timelineScrollViewer is not null && _timelineScrollViewer.ScrollableHeight > 0)
                {
                    _timelineScrollViewer.ChangeView(null, _timelineScrollViewer.ScrollableHeight, null, disableAnimation: true);
                }
                return;
            }

            int targetRowIdx = TimelineRowBuilder.ResolveRowIndexForScrubTarget(_rowProjection, target);
            var targetRow = _rowProjection.Rows[targetRowIdx];

            double viewportH = TimelineListView.ActualHeight > 0 ? TimelineListView.ActualHeight : 600.0;
            double desiredTopInViewport = Math.Clamp(target.NormalizedRatio * viewportH * 0.25, 0.0, viewportH * 0.35);

            if (TimelineListView.ContainerFromIndex(targetRowIdx) is UIElement realizedContainer &&
                _timelineScrollViewer is not null)
            {
                _pendingVirtualizedTargetRowIndex = -1;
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
                _pendingVirtualizedTargetRowIndex = targetRowIdx;
                _pendingVirtualizedDesiredTopPx = desiredTopInViewport;
                TimelineListView.ScrollIntoView(targetRow, ScrollIntoViewAlignment.Leading);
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
            if (_pendingVirtualizedTargetRowIndex < 0 ||
                _pendingVirtualizedTargetRowIndex >= _rowProjection.Rows.Count ||
                _timelineScrollViewer is null)
            {
                return;
            }

            int rowIdx = _pendingVirtualizedTargetRowIndex;
            double desiredTop = _pendingVirtualizedDesiredTopPx;
            _pendingVirtualizedTargetRowIndex = -1;

            if (TimelineListView.ContainerFromIndex(rowIdx) is not UIElement container)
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
