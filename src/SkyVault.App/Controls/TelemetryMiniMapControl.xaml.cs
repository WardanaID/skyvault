using System.Globalization;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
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

    private sealed class ActiveTileVisual
    {
        public required string Key { get; init; }
        public required TelemetryMapStyle Style { get; init; }
        public required int Z { get; init; }
        public required int X { get; init; }
        public required int Y { get; init; }
        public Image? ImageElement { get; set; }
        public bool IsLoaded { get; set; }
        public bool IsFailed { get; set; }
        public long FailedAtTick { get; set; }
    }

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

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = e.NewSize.Width;
        double h = e.NewSize.Height;
        if (w <= 2 || h <= 2) return;

        ViewportClipGrid.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, w, h)
        };

        DrawTacticalGrid(w, h);

        if (!_isAnimatingSize)
        {
            RecalculateAutoFitIfEnabled(w, h);
            RefreshAllVisuals(updateTiles: true);
        }
    }

    private void RecalculateAutoFitIfEnabled(double vw, double vh)
    {
        if (!_isAutoFit || !_trajectory.HasValidCoordinates) return;

        _centerLat = _trajectory.CenterLatitude;
        _centerLon = _trajectory.CenterLongitude;
        _zoom = TelemetryTrajectoryBuilder.ComputeAutoFitZoom(
            _trajectory,
            vw,
            vh,
            paddingPx: _isExpanded ? 34.0 : 24.0);
    }

    private void RefreshAllVisuals(bool updateTiles)
    {
        if (!_trajectory.HasValidCoordinates) return;

        ReprojectVectorsOnly();
        if (updateTiles)
        {
            UpdateSlippyTiles();
        }
    }

    private void ReprojectVectorsOnly()
    {
        if (!_trajectory.HasValidCoordinates) return;

        var (vw, vh) = GetEffectiveViewportSize();
        if (vw <= 4 || vh <= 4) return;

        var pts = _trajectory.Points;
        var fullPointCollection = new PointCollection();
        var fullCasingCollection = new PointCollection();

        double lastPx = double.NaN;
        double lastPy = double.NaN;

        for (int i = 0; i < pts.Count; i++)
        {
            var (px, py) = TelemetryTrajectoryBuilder.ProjectToViewport(
                pts[i].Latitude,
                pts[i].Longitude,
                _centerLat,
                _centerLon,
                _zoom,
                vw,
                vh);

            bool isEndpoint = (i == 0) || (i == pts.Count - 1);
            if (!isEndpoint && !double.IsNaN(lastPx))
            {
                double dx = px - lastPx;
                double dy = py - lastPy;
                if ((dx * dx) + (dy * dy) < 1.44)
                {
                    continue;
                }
            }

            var pt = new Point(px, py);
            fullPointCollection.Add(pt);
            fullCasingCollection.Add(pt);
            lastPx = px;
            lastPy = py;
        }

        FullPathCasingPolyline.Points = fullCasingCollection;
        FullPathPolyline.Points = fullPointCollection;

        // Home marker at first GPS fix
        var home = pts[0];
        var (homeX, homeY) = TelemetryTrajectoryBuilder.ProjectToViewport(
            home.Latitude,
            home.Longitude,
            _centerLat,
            _centerLon,
            _zoom,
            vw,
            vh);
        Canvas.SetLeft(HomeMarkerBadge, homeX - 8.0);
        Canvas.SetTop(HomeMarkerBadge, homeY - 8.0);
        HomeMarkerBadge.Visibility = Visibility.Visible;

        // End point marker if drone moved meaningfully
        if (pts.Count >= 2 && _trajectory.SpanMeters >= 3.0)
        {
            var end = pts[^1];
            var (endX, endY) = TelemetryTrajectoryBuilder.ProjectToViewport(
                end.Latitude,
                end.Longitude,
                _centerLat,
                _centerLon,
                _zoom,
                vw,
                vh);
            Canvas.SetLeft(EndPointDot, endX - 3.5);
            Canvas.SetTop(EndPointDot, endY - 3.5);
            EndPointDot.Visibility = Visibility.Visible;
        }
        else
        {
            EndPointDot.Visibility = Visibility.Collapsed;
        }

        // Traveled path + live drone position & heading
        var pose = _currentPose ?? TelemetryTrajectoryBuilder.InterpolateAt(_trajectory, TimeSpan.Zero);
        if (pose is { } activePose)
        {
            var traveledCollection = new PointCollection();
            var traveledCasing = new PointCollection();
            double prevTx = double.NaN;
            double prevTy = double.NaN;

            int maxIdx = Math.Clamp(activePose.ActivePointIndex, 0, pts.Count - 1);
            for (int i = 0; i <= maxIdx; i++)
            {
                var (tx, ty) = TelemetryTrajectoryBuilder.ProjectToViewport(
                    pts[i].Latitude,
                    pts[i].Longitude,
                    _centerLat,
                    _centerLon,
                    _zoom,
                    vw,
                    vh);

                if (i > 0 && !double.IsNaN(prevTx))
                {
                    double dx = tx - prevTx;
                    double dy = ty - prevTy;
                    if ((dx * dx) + (dy * dy) < 1.44)
                    {
                        continue;
                    }
                }

                var tPt = new Point(tx, ty);
                traveledCollection.Add(tPt);
                traveledCasing.Add(tPt);
                prevTx = tx;
                prevTy = ty;
            }

            var (droneX, droneY) = TelemetryTrajectoryBuilder.ProjectToViewport(
                activePose.Latitude,
                activePose.Longitude,
                _centerLat,
                _centerLon,
                _zoom,
                vw,
                vh);

            var livePt = new Point(droneX, droneY);
            traveledCollection.Add(livePt);
            traveledCasing.Add(livePt);

            TraveledPathCasingPolyline.Points = traveledCasing;
            TraveledPathPolyline.Points = traveledCollection;

            Canvas.SetLeft(DroneMarkerContainer, droneX - 14.0);
            Canvas.SetTop(DroneMarkerContainer, droneY - 14.0);
            DroneHeadingRotate.Angle = activePose.HeadingDegrees;
            DroneMarkerContainer.Visibility = Visibility.Visible;
        }

        // Update dynamic scale bars
        var (compactBarW, compactLabel) = TelemetryTrajectoryBuilder.ComputeNiceScaleBar(_centerLat, _zoom, maxBarWidthPx: 44.0);
        CompactScaleBarLine.Width = compactBarW;
        CompactScaleText.Text = compactLabel;

        var (expandedBarW, expandedLabel) = TelemetryTrajectoryBuilder.ComputeNiceScaleBar(_centerLat, _zoom, maxBarWidthPx: 58.0);
        ExpandedScaleBarLine.Width = expandedBarW;
        ExpandedScaleText.Text = expandedLabel;
    }

    private void UpdateSlippyTiles(bool fetchMissingTiles = true)
    {
        if (!_trajectory.HasValidCoordinates) return;

        var (vw, vh) = GetEffectiveViewportSize();
        if (vw <= 4 || vh <= 4) return;

        _tileSessionCts ??= new CancellationTokenSource();
        var ct = _tileSessionCts.Token;

        int maxNativeZ = MapTileCacheService.GetMaxNativeTileZoom(_mapStyle);
        int targetZ = Math.Clamp((int)Math.Floor(_zoom), 2, maxNativeZ);
        int tileCountAxis = 1 << targetZ;

        var (cnx, cny) = TelemetryTrajectoryBuilder.LatLonToNormalizedMercator(_centerLat, _centerLon);
        double worldPixels = 256.0 * Math.Pow(2.0, _zoom);

        double halfSpanNx = (vw * 0.5) / worldPixels;
        double halfSpanNy = (vh * 0.5) / worldPixels;

        int minTileX = (int)Math.Floor((cnx - halfSpanNx) * tileCountAxis);
        int maxTileX = (int)Math.Floor((cnx + halfSpanNx) * tileCountAxis);
        int minTileY = Math.Clamp((int)Math.Floor((cny - halfSpanNy) * tileCountAxis), 0, tileCountAxis - 1);
        int maxTileY = Math.Clamp((int)Math.Floor((cny + halfSpanNy) * tileCountAxis), 0, tileCountAxis - 1);

        var neededTargetKeys = new HashSet<string>(StringComparer.Ordinal);
        bool allTargetTilesReady = true;

        for (int ty = minTileY; ty <= maxTileY; ty++)
        {
            for (int tx = minTileX; tx <= maxTileX; tx++)
            {
                int wrappedX = ((tx % tileCountAxis) + tileCountAxis) % tileCountAxis;
                string instanceKey = $"{_mapStyle}:{targetZ}:{tx}:{ty}";
                neededTargetKeys.Add(instanceKey);

                if (!_tileVisuals.TryGetValue(instanceKey, out var entry))
                {
                    allTargetTilesReady = false;
                    if (!fetchMissingTiles) continue;

                    var img = new Image
                    {
                        Stretch = Stretch.Fill,
                        IsHitTestVisible = false
                    };
                    entry = new ActiveTileVisual
                    {
                        Key = instanceKey,
                        Style = _mapStyle,
                        Z = targetZ,
                        X = tx,
                        Y = ty,
                        ImageElement = img
                    };
                    _tileVisuals[instanceKey] = entry;
                    TileCanvas.Children.Add(img);
                    _ = LoadTileVisualAsync(entry, wrappedX, ct);
                }
                else if (!entry.IsLoaded)
                {
                    allTargetTilesReady = false;
                }
            }
        }

        // Position all currently tracked visuals and prune unneeded ones
        long nowTick = Environment.TickCount64;
        var keysToRemove = new List<string>();
        foreach (var kv in _tileVisuals)
        {
            var entry = kv.Value;
            if (entry.Style != _mapStyle)
            {
                keysToRemove.Add(kv.Key);
                continue;
            }

            bool isTargetZoom = entry.Z == targetZ;
            if (entry.IsFailed)
            {
                if (!isTargetZoom || !neededTargetKeys.Contains(kv.Key) || (nowTick - entry.FailedAtTick) >= 20_000)
                {
                    keysToRemove.Add(kv.Key);
                }
                continue;
            }

            if (!isTargetZoom && (allTargetTilesReady || !entry.IsLoaded || Math.Abs(entry.Z - targetZ) > 1))
            {
                keysToRemove.Add(kv.Key);
                continue;
            }

            double entryAxis = 1 << entry.Z;
            double tileNx0 = entry.X / entryAxis;
            double tileNy0 = entry.Y / entryAxis;
            double tileSizePx = worldPixels / entryAxis;

            double px = (vw * 0.5) + ((tileNx0 - cnx) * worldPixels);
            double py = (vh * 0.5) + ((tileNy0 - cny) * worldPixels);

            // Prune off-screen tiles of any zoom level
            if (!neededTargetKeys.Contains(kv.Key))
            {
                if (px + tileSizePx < -tileSizePx || px > vw + tileSizePx ||
                    py + tileSizePx < -tileSizePx || py > vh + tileSizePx)
                {
                    keysToRemove.Add(kv.Key);
                    continue;
                }
            }

            if (entry.ImageElement is { } imgEl)
            {
                imgEl.Width = tileSizePx + 0.75;
                imgEl.Height = tileSizePx + 0.75;
                Canvas.SetLeft(imgEl, px);
                Canvas.SetTop(imgEl, py);
                Canvas.SetZIndex(imgEl, isTargetZoom ? 2 : 1);
            }
        }

        foreach (var remKey in keysToRemove)
        {
            if (_tileVisuals.Remove(remKey, out var removed) && removed.ImageElement is { } img)
            {
                img.Source = null;
                TileCanvas.Children.Remove(img);
                removed.ImageElement = null;
            }
        }
    }

    private async Task LoadTileVisualAsync(ActiveTileVisual entry, int wrappedX, CancellationToken ct)
    {
        try
        {
            byte[]? bytes = await MapTileCacheService.Shared
                .GetTileBytesAsync(entry.Style, entry.Z, wrappedX, entry.Y, ct)
                .ConfigureAwait(false);

            if (ct.IsCancellationRequested) return;

            DispatcherQueue.TryEnqueue(async () =>
            {
                if (ct.IsCancellationRequested ||
                    !_tileVisuals.TryGetValue(entry.Key, out var current) ||
                    !ReferenceEquals(current, entry))
                {
                    return;
                }

                if (bytes is null)
                {
                    entry.IsFailed = true;
                    entry.FailedAtTick = Environment.TickCount64;
                    if (entry.ImageElement is { } failedImg)
                    {
                        failedImg.Source = null;
                        TileCanvas.Children.Remove(failedImg);
                        entry.ImageElement = null;
                    }
                    return;
                }

                var bmp = await MapTileCacheService.DecodeTileBitmapOnUiAsync(bytes);
                if (ct.IsCancellationRequested ||
                    !_tileVisuals.TryGetValue(entry.Key, out current) ||
                    !ReferenceEquals(current, entry))
                {
                    return;
                }

                if (bmp is not null && entry.ImageElement is { } imgEl)
                {
                    imgEl.Source = bmp;
                    entry.IsLoaded = true;
                    UpdateSlippyTiles(fetchMissingTiles: false);
                }
                else
                {
                    entry.IsFailed = true;
                    entry.FailedAtTick = Environment.TickCount64;
                    if (entry.ImageElement is { } badImg)
                    {
                        badImg.Source = null;
                        TileCanvas.Children.Remove(badImg);
                        entry.ImageElement = null;
                    }
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void OnControlActualThemeChanged(FrameworkElement sender, object args)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw > 4 && vh > 4)
        {
            DrawTacticalGrid(vw, vh);
        }
    }

    private void DrawTacticalGrid(double w, double h)
    {
        TacticalGridCanvas.Children.Clear();
        const double Step = 34.0;
        bool isLight = ActualTheme == ElementTheme.Light;
        TileCanvas.Opacity = isLight ? 0.98 : 0.88;

        var gridBrush = new SolidColorBrush(
            isLight
                ? Windows.UI.Color.FromArgb(0x26, 0x02, 0x84, 0xC7)
                : Windows.UI.Color.FromArgb(0x18, 0x38, 0xBD, 0xF8));

        for (double x = Step; x < w; x += Step)
        {
            TacticalGridCanvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Line
            {
                X1 = x,
                Y1 = 0,
                X2 = x,
                Y2 = h,
                Stroke = gridBrush,
                StrokeThickness = 1
            });
        }

        for (double y = Step; y < h; y += Step)
        {
            TacticalGridCanvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Line
            {
                X1 = 0,
                Y1 = y,
                X2 = w,
                Y2 = y,
                Stroke = gridBrush,
                StrokeThickness = 1
            });
        }
    }

    private void ZoomByDeltaAt(double zoomDelta, double anchorX, double anchorY)
    {
        if (!_trajectory.HasValidCoordinates) return;

        var (vw, vh) = GetEffectiveViewportSize();
        double oldZoom = _zoom;
        double newZoom = Math.Clamp(
            oldZoom + zoomDelta,
            TelemetryTrajectoryBuilder.MinZoomLevel,
            TelemetryTrajectoryBuilder.MaxZoomLevel);

        if (Math.Abs(newZoom - oldZoom) < 0.001) return;

        _isAutoFit = false;
        (_centerLat, _centerLon) = TelemetryTrajectoryBuilder.ComputeCursorAnchoredCenter(
            _centerLat,
            _centerLon,
            oldZoom,
            newZoom,
            anchorX,
            anchorY,
            vw,
            vh);
        _zoom = newZoom;

        RefreshAllVisuals(updateTiles: true);
    }

    private void OnRootPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!_trajectory.HasValidCoordinates) return;

        var pt = e.GetCurrentPoint(ViewportClipGrid);
        int delta = pt.Properties.MouseWheelDelta;
        if (delta == 0) return;

        e.Handled = true;

        if (!_isExpanded)
        {
            SetExpanded(true, animate: true);
        }

        double zoomDelta = (delta / 120.0) * 0.5;
        ZoomByDeltaAt(zoomDelta, pt.Position.X, pt.Position.Y);
    }

    private void OnZoomInClicked(object sender, RoutedEventArgs e)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        ZoomByDeltaAt(+0.75, vw * 0.5, vh * 0.5);
    }

    private void OnZoomOutClicked(object sender, RoutedEventArgs e)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        ZoomByDeltaAt(-0.75, vw * 0.5, vh * 0.5);
    }

    private void OnResetFitClicked(object sender, RoutedEventArgs e)
    {
        if (!_trajectory.HasValidCoordinates) return;

        _isAutoFit = true;
        var (vw, vh) = GetEffectiveViewportSize();
        RecalculateAutoFitIfEnabled(vw, vh);
        RefreshAllVisuals(updateTiles: true);
    }

    private void OnLayerToggleClicked(object sender, RoutedEventArgs e)
    {
        _mapStyle = _mapStyle == TelemetryMapStyle.Satellite
            ? TelemetryMapStyle.Street
            : TelemetryMapStyle.Satellite;

        UpdateLocalizedLabels();
        ResetTileSession();
        UpdateSlippyTiles(fetchMissingTiles: true);
    }

    private void OnCollapseClicked(object sender, RoutedEventArgs e)
    {
        SetExpanded(false, animate: true);
    }

    private void OnSurfacePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(ViewportClipGrid);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
        {
            return;
        }

        e.Handled = true;
        _isPointerPressed = true;
        _wasDragged = false;
        _activePointerId = e.Pointer.PointerId;
        _pointerDownPoint = pt.Position;

        (_panStartCenterNx, _panStartCenterNy) = TelemetryTrajectoryBuilder.LatLonToNormalizedMercator(_centerLat, _centerLon);
        MapInteractionSurface.CapturePointer(e.Pointer);
    }

    private void OnSurfacePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPointerPressed || e.Pointer.PointerId != _activePointerId) return;

        var pos = e.GetCurrentPoint(ViewportClipGrid).Position;
        double dx = pos.X - _pointerDownPoint.X;
        double dy = pos.Y - _pointerDownPoint.Y;

        if (!_wasDragged && ((dx * dx) + (dy * dy)) >= (DragThresholdPixels * DragThresholdPixels))
        {
            if (!_isExpanded)
            {
                // Keep compact single-click behavior clean; only pan when expanded
                return;
            }
            _wasDragged = true;
            _isAutoFit = false;
            UpdateCursorSafe(InputSystemCursorShape.SizeAll);
        }

        if (_wasDragged && _isExpanded)
        {
            e.Handled = true;
            double worldPixels = 256.0 * Math.Pow(2.0, _zoom);
            double newNx = _panStartCenterNx - (dx / worldPixels);
            double newNy = _panStartCenterNy - (dy / worldPixels);
            (_centerLat, _centerLon) = TelemetryTrajectoryBuilder.NormalizedMercatorToLatLon(newNx, newNy);
            RefreshAllVisuals(updateTiles: true);
        }
    }

    private void OnSurfacePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPointerPressed || e.Pointer.PointerId != _activePointerId) return;

        e.Handled = true;
        bool dragged = _wasDragged;
        ReleasePointerState(e.Pointer);

        if (!dragged)
        {
            SetExpanded(!_isExpanded, animate: true);
        }
    }

    private void OnSurfacePointerCanceled(object sender, PointerRoutedEventArgs e) => ReleasePointerState(e.Pointer);
    private void OnSurfacePointerCaptureLost(object sender, PointerRoutedEventArgs e) => ReleasePointerState(null);

    private void OnSurfacePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPointerPressed)
        {
            UpdateCursorSafe(InputSystemCursorShape.Hand);
        }
    }

    private void OnSurfacePointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPointerPressed)
        {
            UpdateCursorSafe(InputSystemCursorShape.Hand);
        }
    }

    private void ReleasePointerState(Pointer? pointer)
    {
        _isPointerPressed = false;
        _wasDragged = false;
        if (pointer is not null)
        {
            try { MapInteractionSurface.ReleasePointerCapture(pointer); } catch { }
        }
        UpdateCursorSafe(InputSystemCursorShape.Hand);
    }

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

    private void ClearVectorVisuals()
    {
        FullPathCasingPolyline.Points.Clear();
        FullPathPolyline.Points.Clear();
        TraveledPathCasingPolyline.Points.Clear();
        TraveledPathPolyline.Points.Clear();
        HomeMarkerBadge.Visibility = Visibility.Collapsed;
        EndPointDot.Visibility = Visibility.Collapsed;
        DroneMarkerContainer.Visibility = Visibility.Collapsed;
    }

    private void ResetTileSession()
    {
        var prev = Interlocked.Exchange(ref _tileSessionCts, new CancellationTokenSource());
        prev?.Cancel();
        prev?.Dispose();
        foreach (var kv in _tileVisuals)
        {
            if (kv.Value.ImageElement is { } img)
            {
                img.Source = null;
                kv.Value.ImageElement = null;
            }
        }
        _tileVisuals.Clear();
        TileCanvas.Children.Clear();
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

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
    {
        LocalizationService.Instance.PropertyChanged -= OnLocalizationChanged;
        StopSizeAnimation();
        ResetTileSession();
    }
}
