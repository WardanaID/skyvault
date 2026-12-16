using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Controls;

public sealed partial class TimelineScrubberControl
{
    private static readonly Brush DarkRailPillBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(200, 11, 17, 32));
    private static readonly Brush DarkLabelTextBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 148, 163, 184));
    private static readonly Brush DarkDotBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(145, 148, 163, 184));

    private static readonly Brush LightRailPillBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(228, 241, 245, 249));
    private static readonly Brush LightLabelTextBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 71, 85, 105));
    private static readonly Brush LightDotBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(145, 100, 116, 139));

    private void RebuildMarkersVisuals()
    {
        MarkersCanvas.Children.Clear();
        if (!_layout.HasGroups || ActualHeight <= 24)
        {
            return;
        }

        double trackH = UsableTrackHeight;
        bool isLight = ActualTheme == ElementTheme.Light;
        var pillBrush = isLight ? LightRailPillBrush : DarkRailPillBrush;
        var textBrush = isLight ? LightLabelTextBrush : DarkLabelTextBrush;
        var dotBrush = isLight ? LightDotBrush : DarkDotBrush;

        foreach (var marker in _layout.Markers)
        {
            double y = TrackTopPadding + (Math.Clamp(marker.NormalizedPosition, 0.0, 1.0) * trackH);

            if (marker.Kind == TimelineRailMarkerKind.PrimaryLabel)
            {
                var tb = new TextBlock
                {
                    Text = marker.Label,
                    FontSize = Math.Clamp(UiScalingService.Instance.ScaleFontSize(10.5), 8.0, 15.0),
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    Foreground = textBrush,
                    TextAlignment = TextAlignment.Right
                };

                var pill = new Border
                {
                    Padding = new Thickness(5, 1.5, 5, 1.5),
                    CornerRadius = new CornerRadius(5),
                    Background = pillBrush,
                    Child = tb
                };

                pill.Measure(new Windows.Foundation.Size(RailColumnWidth, 32));
                double desiredW = pill.DesiredSize.Width;
                double desiredH = pill.DesiredSize.Height;

                double left = Math.Max(1.0, RailColumnWidth - desiredW - 5.0);
                double top = Math.Clamp(y - (desiredH * 0.5), 2.0, Math.Max(2.0, ActualHeight - desiredH - 2.0));

                Canvas.SetLeft(pill, left);
                Canvas.SetTop(pill, top);
                MarkersCanvas.Children.Add(pill);
            }
            else
            {
                const double dotSize = 4.0;
                var dot = new Ellipse
                {
                    Width = dotSize,
                    Height = dotSize,
                    Fill = dotBrush
                };

                // Align dot center with the vertical TrackAxisLine (Margin Right = 12, Width = 1.5 -> center at RailColumnWidth - 12.75)
                double left = RailColumnWidth - 12.75 - (dotSize * 0.5);
                double top = Math.Clamp(y - (dotSize * 0.5), 4.0, Math.Max(4.0, ActualHeight - dotSize - 4.0));

                Canvas.SetLeft(dot, left);
                Canvas.SetTop(dot, top);
                MarkersCanvas.Children.Add(dot);
            }
        }
    }

    private void UpdateActiveThumbVisualPosition()
    {
        if (ActualHeight <= 10)
        {
            return;
        }

        double trackH = UsableTrackHeight;
        double exactY = TrackTopPadding + (_activeNormalizedRatio * trackH);

        // 1. Compact rail handle bar on right edge
        double barH = RailThumbBar.Height > 0 ? RailThumbBar.Height : 24.0;
        double barLeft = RailColumnWidth - 5.0;
        double barTop = Math.Clamp(exactY - (barH * 0.5), 4.0, Math.Max(4.0, ActualHeight - barH - 4.0));
        Canvas.SetLeft(RailThumbBar, barLeft);
        Canvas.SetTop(RailThumbBar, barTop);

        // 2. Protruding Google Photos-style active badge (bottom accent line aligns with exactY)
        double badgeW = ActiveThumbBadge.ActualWidth;
        double badgeH = ActiveThumbBadge.ActualHeight;
        if (badgeW <= 1 || badgeH <= 1)
        {
            ActiveThumbBadge.Measure(new Windows.Foundation.Size(ActualWidth > 0 ? ActualWidth : 196, 64));
            badgeW = ActiveThumbBadge.DesiredSize.Width;
            badgeH = ActiveThumbBadge.DesiredSize.Height;
        }

        double totalW = ActualWidth > 0 ? ActualWidth : 196.0;
        double badgeLeft = Math.Max(0.0, totalW - badgeW - 2.0);
        // Align the bottom glowing accent bar directly with exactY while clamping inside control bounds
        double badgeTop = Math.Clamp(exactY - badgeH + 1.5, 2.0, Math.Max(2.0, ActualHeight - badgeH - 2.0));

        Canvas.SetLeft(ActiveThumbBadge, badgeLeft);
        Canvas.SetTop(ActiveThumbBadge, badgeTop);
    }

    private void UpdateHoverPreviewVisual()
    {
        if (!_isPointerOverRail || _isScrubbing || !_hoverRatio.HasValue || !_layout.HasGroups || ActualHeight <= 10)
        {
            HoverPreviewBadge.Visibility = Visibility.Collapsed;
            return;
        }

        double trackH = UsableTrackHeight;
        double hoverY = TrackTopPadding + (_hoverRatio.Value * trackH);
        double activeY = TrackTopPadding + (_activeNormalizedRatio * trackH);

        // Hide hover preview when close to the active thumb badge so badges never overlap
        if (ActiveThumbBadge.Visibility == Visibility.Visible && Math.Abs(hoverY - activeY) < 30.0)
        {
            HoverPreviewBadge.Visibility = Visibility.Collapsed;
            return;
        }

        var target = TimelineScrubberCalculator.ResolveAtRatio(_layout, _hoverRatio.Value);
        HoverPreviewText.Text = TimelineScrubberCalculator.FormatSliderBadgeText(target.Date, _languageCode, includeDay: true);

        HoverPreviewBadge.Measure(new Windows.Foundation.Size(ActualWidth > 0 ? ActualWidth : 196, 48));
        double previewW = HoverPreviewBadge.ActualWidth > 1 ? HoverPreviewBadge.ActualWidth : HoverPreviewBadge.DesiredSize.Width;
        double previewH = HoverPreviewBadge.ActualHeight > 1 ? HoverPreviewBadge.ActualHeight : HoverPreviewBadge.DesiredSize.Height;

        double totalW = ActualWidth > 0 ? ActualWidth : 196.0;
        double left = Math.Max(0.0, totalW - previewW - 10.0);
        double top = Math.Clamp(hoverY - (previewH * 0.5), 2.0, Math.Max(2.0, ActualHeight - previewH - 2.0));

        Canvas.SetLeft(HoverPreviewBadge, left);
        Canvas.SetTop(HoverPreviewBadge, top);
        HoverPreviewBadge.Visibility = Visibility.Visible;
    }

    private void EnsureActiveBadgePopulated()
    {
        if (string.IsNullOrWhiteSpace(ActiveThumbText.Text) && _layout.HasGroups)
        {
            var target = TimelineScrubberCalculator.ResolveAtRatio(_layout, _activeNormalizedRatio);
            ActiveThumbText.Text = TimelineScrubberCalculator.FormatSliderBadgeText(target.Date, _languageCode, includeDay: true);
            UpdateActiveThumbVisualPosition();
        }
    }

    private void ShowActiveBadgeAnimated()
    {
        CompositionMotionHelper.SetFloatingVisibleAnimated(
            ActiveThumbBadge,
            shouldShow: true,
            offsetX: 12f,
            offsetY: 0f,
            hiddenScale: 0.96f,
            enterDurationMs: 160,
            exitDurationMs: 145);
    }

    private void HideActiveBadgeAnimated()
    {
        CompositionMotionHelper.SetFloatingVisibleAnimated(
            ActiveThumbBadge,
            shouldShow: false,
            offsetX: 10f,
            offsetY: 0f,
            hiddenScale: 0.96f,
            enterDurationMs: 160,
            exitDurationMs: 150);
    }

    private void RestartBadgeAutoHideIfIdle()
    {
        _badgeHideTimer.Stop();
        if (!_isScrubbing && !_isPointerOverRail)
        {
            _badgeHideTimer.Start();
        }
    }

    private void OnBadgeHideTimerTick(object? sender, object e)
    {
        _badgeHideTimer.Stop();
        if (!_isScrubbing && !_isPointerOverRail)
        {
            HideActiveBadgeAnimated();
        }
    }

    private void SetRailHighlightState(bool active)
    {
        TrackHoverBackdrop.Opacity = active ? 1.0 : 0.0;
        TrackAxisLine.Opacity = active ? 0.78 : 0.42;
        RailThumbBar.Opacity = active ? 1.0 : 0.82;
        RailThumbBar.Width = active ? 4.5 : 3.5;
    }
}
