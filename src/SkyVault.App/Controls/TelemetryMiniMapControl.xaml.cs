using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkyVault.App.Services;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Windows.Foundation;

namespace SkyVault.App.Controls;

public sealed partial class TelemetryMiniMapControl : UserControl
{
    private const double CompactWidth = 200.0;
    private const double CompactHeight = 148.0;
    private const double ExpandedWidth = 340.0;
    private const double ExpandedHeight = 248.0;
    private const double DragThresholdPixels = 4.5;

    private readonly Dictionary<string, ActiveTileVisual> _tileVisuals = new(StringComparer.Ordinal);
    private CancellationTokenSource? _tileSessionCts;

    private DroneTrajectorySummary _trajectory = DroneTrajectorySummary.Empty;
    private DroneMapPose? _currentPose;
    private TelemetryMapStyle _mapStyle = TelemetryMapStyle.Satellite;

    private bool _isExpanded;
    private bool _isAutoFit = true;
    private double _centerLat;
    private double _centerLon;
    private double _zoom = 16.8;

    // Smooth resize state
    private bool _isAnimatingSize;
    private long _animStartTick;
    private double _animFromW;
    private double _animFromH;
    private double _animTargetW = CompactWidth;
    private double _animTargetH = CompactHeight;
    private double _animBaseZoom;
    private bool _preserveManualGeographicFrameOnResize;

    // Pointer pan/click state
    private bool _isPointerPressed;
    private bool _wasDragged;
    private uint _activePointerId;
    private Point _pointerDownPoint;
    private double _panStartCenterNx;
    private double _panStartCenterNy;

    public bool IsExpanded => _isExpanded;
    public double TargetWidth => _isExpanded ? ExpandedWidth : CompactWidth;
    public double TargetHeight => _isExpanded ? ExpandedHeight : CompactHeight;
    public event EventHandler<bool>? ExpandedStateChanged;

    public TelemetryMiniMapControl()
    {
        InitializeComponent();
        ActualThemeChanged += OnControlActualThemeChanged;
        Loaded += OnControlLoaded;
        Unloaded += OnControlUnloaded;
        UpdateCursorSafe(InputSystemCursorShape.Hand);
        UpdateLocalizedLabels();
        ApplyExpandedChromeState();
    }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        LocalizationService.Instance.PropertyChanged -= OnLocalizationChanged;
        LocalizationService.Instance.PropertyChanged += OnLocalizationChanged;
        UpdateLocalizedLabels();
        ApplyExpandedChromeState();
    }

    private void OnLocalizationChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            UpdateLocalizedLabels();
            ApplyExpandedChromeState();
        });
    }

    private void OnControlActualThemeChanged(FrameworkElement sender, object args)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw > 4 && vh > 4)
        {
            DrawTacticalGrid(vw, vh);
        }
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
    {
        LocalizationService.Instance.PropertyChanged -= OnLocalizationChanged;
        StopSizeAnimation();
        ResetTileSession();
    }

    public void SetTrajectory(DroneTrajectorySummary trajectory, TimeSpan initialPosition)
    {
        ResetTileSession();
        _trajectory = trajectory ?? DroneTrajectorySummary.Empty;

        if (!_trajectory.HasValidCoordinates)
        {
            _currentPose = null;
            ClearVectorVisuals();
            return;
        }

        _isAutoFit = true;
        _centerLat = _trajectory.CenterLatitude;
        _centerLon = _trajectory.CenterLongitude;

        var (vw, vh) = GetEffectiveViewportSize();
        _zoom = TelemetryTrajectoryBuilder.ComputeAutoFitZoom(
            _trajectory,
            vw,
            vh,
            paddingPx: _isExpanded ? 34.0 : 24.0);

        _currentPose = TelemetryTrajectoryBuilder.InterpolateAt(_trajectory, initialPosition);

        UpdateLocalizedLabels();
        RefreshAllVisuals(updateTiles: true);
    }

    public void ClearTrajectory()
    {
        ResetTileSession();
        _trajectory = DroneTrajectorySummary.Empty;
        _currentPose = null;
        ClearVectorVisuals();
    }

    public void CollapseImmediate()
    {
        StopSizeAnimation();
        _isExpanded = false;
        Width = CompactWidth;
        Height = CompactHeight;
        _animTargetW = CompactWidth;
        _animTargetH = CompactHeight;

        ApplyExpandedChromeState();
        ExpandedStateChanged?.Invoke(this, false);

        if (_trajectory.HasValidCoordinates)
        {
            _isAutoFit = true;
            _centerLat = _trajectory.CenterLatitude;
            _centerLon = _trajectory.CenterLongitude;
            _zoom = TelemetryTrajectoryBuilder.ComputeAutoFitZoom(_trajectory, CompactWidth, CompactHeight, paddingPx: 24.0);
            RefreshAllVisuals(updateTiles: true);
        }
    }

    public void UpdatePlaybackPosition(TimeSpan position)
    {
        if (!_trajectory.HasValidCoordinates) return;

        var nextPose = TelemetryTrajectoryBuilder.InterpolateAt(_trajectory, position);
        if (nextPose is null) return;

        _currentPose = nextPose;
        ReprojectVectorsOnly();
    }

    public void SetExpanded(bool expanded, bool animate = true)
    {
        if (_isExpanded == expanded && !_isAnimatingSize) return;

        double currentW = ActualWidth > 10 ? ActualWidth : Width;
        double currentH = ActualHeight > 10 ? ActualHeight : Height;
        double targetW = expanded ? ExpandedWidth : CompactWidth;
        double targetH = expanded ? ExpandedHeight : CompactHeight;

        _isExpanded = expanded;
        ApplyExpandedChromeState();
        ExpandedStateChanged?.Invoke(this, expanded);

        if (!animate || currentW <= 10 || currentH <= 10)
        {
            StopSizeAnimation();
            if (!_isAutoFit && currentW > 10)
            {
                _zoom = Math.Clamp(
                    _zoom + Math.Log2(targetW / currentW),
                    TelemetryTrajectoryBuilder.MinZoomLevel,
                    TelemetryTrajectoryBuilder.MaxZoomLevel);
            }
            Width = targetW;
            Height = targetH;
            RecalculateAutoFitIfEnabled(targetW, targetH);
            RefreshAllVisuals(updateTiles: true);
            return;
        }

        _animFromW = currentW;
        _animFromH = currentH;
        _animTargetW = targetW;
        _animTargetH = targetH;
        _animBaseZoom = _zoom;
        _preserveManualGeographicFrameOnResize = !_isAutoFit;
        _animStartTick = Environment.TickCount64;

        if (!_isAnimatingSize)
        {
            _isAnimatingSize = true;
            CompositionTarget.Rendering += OnResizeAnimationTick;
        }
    }

    private void OnResizeAnimationTick(object? sender, object e)
    {
        const double DurationMs = 175.0;
        double elapsed = Environment.TickCount64 - _animStartTick;
        double rawT = Math.Clamp(elapsed / DurationMs, 0.0, 1.0);
        // Cubic ease-out
        double inv = 1.0 - rawT;
        double eased = 1.0 - (inv * inv * inv);

        double w = _animFromW + ((_animTargetW - _animFromW) * eased);
        double h = _animFromH + ((_animTargetH - _animFromH) * eased);

        Width = w;
        Height = h;

        if (_isAutoFit)
        {
            RecalculateAutoFitIfEnabled(w, h);
        }
        else if (_preserveManualGeographicFrameOnResize && _animFromW > 10)
        {
            _zoom = Math.Clamp(
                _animBaseZoom + Math.Log2(w / _animFromW),
                TelemetryTrajectoryBuilder.MinZoomLevel,
                TelemetryTrajectoryBuilder.MaxZoomLevel);
        }

        RefreshAllVisuals(updateTiles: true);

        if (rawT >= 1.0)
        {
            StopSizeAnimation();
            Width = _animTargetW;
            Height = _animTargetH;
            RefreshAllVisuals(updateTiles: true);
        }
    }

    private void StopSizeAnimation()
    {
        if (_isAnimatingSize)
        {
            _isAnimatingSize = false;
            CompositionTarget.Rendering -= OnResizeAnimationTick;
        }
    }

    private void ApplyExpandedChromeState()
    {
        CompactChromeGrid.Visibility = _isExpanded ? Visibility.Collapsed : Visibility.Visible;
        ExpandedChromeGrid.Visibility = _isExpanded ? Visibility.Visible : Visibility.Collapsed;
        RootCardBorder.BorderThickness = new Thickness(_isExpanded ? 1.6 : 1.2);

        bool isId = IsIndonesianLanguage();
        string tip = _isExpanded
            ? (isId
                ? "Scroll atau klik +/- untuk zoom • Geser untuk menggerakkan peta • Klik untuk mengecilkan"
                : "Scroll or click +/- to zoom • Drag to pan • Click to shrink")
            : (isId
                ? "Klik untuk memperbesar & zoom peta lintasan"
                : "Click to expand & zoom trajectory map");
        ToolTipService.SetToolTip(MapInteractionSurface, tip);

        UpdateCursorSafe(InputSystemCursorShape.Hand);
    }

    private void UpdateLocalizedLabels()
    {
        bool isId = IsIndonesianLanguage();
        CompactTitleText.Text = isId ? "Lintasan" : "Flight Path";

        LayerModeText.Text = _mapStyle == TelemetryMapStyle.Satellite
            ? (isId ? "Satelit" : "Satellite")
            : (isId ? "Peta" : "Street");

        ToolTipService.SetToolTip(
            LayerToggleBtn,
            isId ? "Ganti Tampilan Peta (Satelit / Peta Jalan)" : "Switch Map Layer (Satellite / Street)");
        ToolTipService.SetToolTip(
            ResetViewBtn,
            isId ? "Pusatkan & paskan seluruh lintasan" : "Center & fit full flight path");
        ToolTipService.SetToolTip(
            CollapseMapBtn,
            isId ? "Perkecil jendela peta" : "Collapse map window");
        ToolTipService.SetToolTip(
            ZoomInBtn,
            isId ? "Perbesar Zoom (+)" : "Zoom In (+)");
        ToolTipService.SetToolTip(
            ZoomOutBtn,
            isId ? "Perkecil Zoom (-)" : "Zoom Out (-)");

        if (_trajectory.HasValidCoordinates)
        {
            double totalMeters = _trajectory.TotalPathLengthMeters;
            ExpandedPathSummaryText.Text = totalMeters >= 1000.0
                ? (isId ? $"Rute {totalMeters / 1000.0:0.00} km" : $"Path {totalMeters / 1000.0:0.00} km")
                : (totalMeters >= 2.0
                    ? (isId ? $"Rute {totalMeters:0} m" : $"Path {totalMeters:0} m")
                    : (isId ? "Posisi Hover" : "Hover Point"));
        }
    }

    private static bool IsIndonesianLanguage() =>
        LocalizationService.Instance.LanguageCode.StartsWith("id", StringComparison.OrdinalIgnoreCase);

    private (double Width, double Height) GetEffectiveViewportSize()
    {
        double vw = ViewportClipGrid.ActualWidth > 4
            ? ViewportClipGrid.ActualWidth
            : (!double.IsNaN(Width) && Width > 4 ? Width : (_isExpanded ? ExpandedWidth : CompactWidth));
        double vh = ViewportClipGrid.ActualHeight > 4
            ? ViewportClipGrid.ActualHeight
            : (!double.IsNaN(Height) && Height > 4 ? Height : (_isExpanded ? ExpandedHeight : CompactHeight));
        return (vw, vh);
    }

    private void UpdateCursorSafe(InputSystemCursorShape shape)
    {
        try
        {
            ProtectedCursor = InputSystemCursor.Create(shape);
        }
        catch
        {
        }
    }
}
