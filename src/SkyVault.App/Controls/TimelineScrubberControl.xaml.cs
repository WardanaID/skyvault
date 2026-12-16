using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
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
}
