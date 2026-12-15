using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Controls;

public sealed partial class TimelineScrubberControl : UserControl
{
    public const double TrackTopPadding = 18.0;
    public const double TrackBottomPadding = 18.0;
    private const double RailColumnWidth = 52.0;
    private const double LabelMagnetRadiusPx = 11.0;

    private static readonly Brush DarkRailPillBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(200, 11, 17, 32));
    private static readonly Brush DarkLabelTextBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 148, 163, 184));
    private static readonly Brush DarkDotBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(145, 148, 163, 184));

    private static readonly Brush LightRailPillBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(228, 241, 245, 249));
    private static readonly Brush LightLabelTextBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 71, 85, 105));
    private static readonly Brush LightDotBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(145, 100, 116, 139));

    private readonly DispatcherTimer _badgeHideTimer;
    private TimelineScrubberLayout _layout = TimelineScrubberLayout.Empty;
    private string _languageCode = "id-ID";
    private double _activeNormalizedRatio;
    private double _pressStartY;
    private bool _hasMovedBeyondSnapThreshold;
    private bool _isPointerOverRail;
    private bool _isScrubbing;
    private double? _hoverRatio;

    public event EventHandler<double>? ScrubStarted;
    public event EventHandler<double>? ScrubRequested;
    public event EventHandler? ScrubCompleted;
    public event EventHandler<int>? WheelScrollRequested;

    public bool IsScrubbing => _isScrubbing;

    public double UsableTrackHeight => Math.Max(48.0, ActualHeight - TrackTopPadding - TrackBottomPadding);

    public TimelineScrubberControl()
    {
        _badgeHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1300) };
        _badgeHideTimer.Tick += OnBadgeHideTimerTick;

        InitializeComponent();

        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
        ActualThemeChanged += (_, _) => RebuildMarkersVisuals();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UiScalingService.Instance.ScaleChanged -= OnScaleChanged;
        UiScalingService.Instance.ScaleChanged += OnScaleChanged;
        RebuildMarkersVisuals();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        UiScalingService.Instance.ScaleChanged -= OnScaleChanged;
        _badgeHideTimer.Stop();
    }

    private void OnScaleChanged(object? sender, EventArgs e)
    {
        RebuildMarkersVisuals();
    }

    public void SetTooltipText(string tooltip)
    {
        ToolTipService.SetToolTip(ScrubberHitSurface, string.IsNullOrWhiteSpace(tooltip) ? null : tooltip);
    }

    public void ApplyLayout(TimelineScrubberLayout layout, string languageCode)
    {
        _layout = layout ?? TimelineScrubberLayout.Empty;
        _languageCode = string.IsNullOrWhiteSpace(languageCode) ? "id-ID" : languageCode;

        Visibility = _layout.HasGroups ? Visibility.Visible : Visibility.Collapsed;
        RebuildMarkersVisuals();
        UpdateActiveThumbVisualPosition();
        UpdateHoverPreviewVisual();
    }

    public void UpdateFromViewportScroll(double normalizedRatio, string badgeText, bool showFloatingBadge)
    {
        if (_isScrubbing)
        {
            return;
        }

        _activeNormalizedRatio = double.IsNaN(normalizedRatio)
            ? 0.0
            : Math.Clamp(normalizedRatio, 0.0, 1.0);

        if (!string.IsNullOrWhiteSpace(badgeText))
        {
            ActiveThumbText.Text = badgeText;
        }

        UpdateActiveThumbVisualPosition();
        UpdateHoverPreviewVisual();

        if (showFloatingBadge && _layout.HasGroups)
        {
            ShowActiveBadgeAnimated();
            RestartBadgeAutoHideIfIdle();
        }
    }

    public void SetActiveBadgeText(string badgeText)
    {
        if (!string.IsNullOrWhiteSpace(badgeText))
        {
            ActiveThumbText.Text = badgeText;
            UpdateActiveThumbVisualPosition();
        }
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        RebuildMarkersVisuals();
        UpdateActiveThumbVisualPosition();
        UpdateHoverPreviewVisual();
    }

    private void OnBadgeSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateActiveThumbVisualPosition();
        UpdateHoverPreviewVisual();
    }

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

    private void OnRailPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!_layout.HasGroups) return;

        _isPointerOverRail = true;
        _badgeHideTimer.Stop();
        SetRailHighlightState(active: true);

        double pointerY = e.GetCurrentPoint(RootGrid).Position.Y;
        _hoverRatio = ResolvePointerRatio(pointerY, allowLabelSnap: true);

        EnsureActiveBadgePopulated();
        ShowActiveBadgeAnimated();
        UpdateHoverPreviewVisual();
    }

    private void OnRailPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOverRail = false;
        _hoverRatio = null;
        UpdateHoverPreviewVisual();

        if (!_isScrubbing)
        {
            SetRailHighlightState(active: false);
            RestartBadgeAutoHideIfIdle();
        }
    }

    private void OnRailPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_layout.HasGroups) return;

        var pt = e.GetCurrentPoint(RootGrid);
        if (!pt.Properties.IsLeftButtonPressed && pt.PointerDeviceType == PointerDeviceType.Mouse)
        {
            return;
        }

        _badgeHideTimer.Stop();
        _isScrubbing = true;
        _pressStartY = pt.Position.Y;
        _hasMovedBeyondSnapThreshold = false;

        ScrubberHitSurface.CapturePointer(e.Pointer);
        SetRailHighlightState(active: true);
        HoverPreviewBadge.Visibility = Visibility.Collapsed;

        double ratio = ResolvePointerRatio(pt.Position.Y, allowLabelSnap: true);
        ApplyInteractiveScrubRatio(ratio, isInitialPress: true);
        e.Handled = true;
    }

    private void OnRailPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_layout.HasGroups) return;

        double y = e.GetCurrentPoint(RootGrid).Position.Y;

        if (_isScrubbing)
        {
            if (!_hasMovedBeyondSnapThreshold && Math.Abs(y - _pressStartY) > 3.5)
            {
                _hasMovedBeyondSnapThreshold = true;
            }

            double ratio = ResolvePointerRatio(y, allowLabelSnap: !_hasMovedBeyondSnapThreshold);
            ApplyInteractiveScrubRatio(ratio, isInitialPress: false);
            e.Handled = true;
        }
        else if (_isPointerOverRail)
        {
            _hoverRatio = ResolvePointerRatio(y, allowLabelSnap: true);
            UpdateHoverPreviewVisual();
        }
    }

    private void OnRailPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_isScrubbing)
        {
            ScrubberHitSurface.ReleasePointerCapture(e.Pointer);
            FinishInteractiveScrub();
            e.Handled = true;
        }
    }

    private void OnRailPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_isScrubbing)
        {
            FinishInteractiveScrub();
        }
    }

    private void OnRailPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_isScrubbing)
        {
            FinishInteractiveScrub();
        }
    }

    private void OnRailPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!_layout.HasGroups) return;
        int delta = e.GetCurrentPoint(RootGrid).Properties.MouseWheelDelta;
        if (delta != 0)
        {
            WheelScrollRequested?.Invoke(this, delta);
            e.Handled = true;
        }
    }

    private void ApplyInteractiveScrubRatio(double ratio, bool isInitialPress)
    {
        _activeNormalizedRatio = ratio;
        var target = TimelineScrubberCalculator.ResolveAtRatio(_layout, ratio);
        ActiveThumbText.Text = TimelineScrubberCalculator.FormatSliderBadgeText(target.Date, _languageCode, includeDay: true);
        UpdateActiveThumbVisualPosition();
        ShowActiveBadgeAnimated();

        if (isInitialPress)
        {
            ScrubStarted?.Invoke(this, ratio);
        }

        ScrubRequested?.Invoke(this, ratio);
    }

    private void FinishInteractiveScrub()
    {
        _isScrubbing = false;
        ScrubCompleted?.Invoke(this, EventArgs.Empty);

        if (!_isPointerOverRail)
        {
            SetRailHighlightState(active: false);
            RestartBadgeAutoHideIfIdle();
        }
        else
        {
            UpdateHoverPreviewVisual();
        }
    }

    private double ResolvePointerRatio(double pointerY, bool allowLabelSnap)
    {
        double trackH = UsableTrackHeight;
        double rawRatio = Math.Clamp((pointerY - TrackTopPadding) / trackH, 0.0, 1.0);

        if (allowLabelSnap && _layout.Markers.Count > 0)
        {
            double bestDist = LabelMagnetRadiusPx;
            TimelineRailMarker? snapped = null;

            foreach (var m in _layout.Markers)
            {
                if (m.Kind != TimelineRailMarkerKind.PrimaryLabel) continue;
                double markerY = TrackTopPadding + (m.NormalizedPosition * trackH);
                double dist = Math.Abs(pointerY - markerY);
                if (dist <= bestDist)
                {
                    bestDist = dist;
                    snapped = m;
                }
            }

            if (snapped.HasValue)
            {
                // Nudge slightly inside the target group's span so boundary binary search always selects TargetGroupIndex
                int idx = Math.Clamp(snapped.Value.TargetGroupIndex, 0, _layout.GroupSpans.Count - 1);
                var span = _layout.GroupSpans[idx];
                double spanMidBias = Math.Min(span.NormalizedEnd, span.NormalizedStart + Math.Min(0.0005, (span.NormalizedEnd - span.NormalizedStart) * 0.1));
                return Math.Clamp(spanMidBias, 0.0, 1.0);
            }
        }

        return rawRatio;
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
