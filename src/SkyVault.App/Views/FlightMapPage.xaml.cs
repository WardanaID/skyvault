using System.ComponentModel;
using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using SkyVault.App.Controls;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.App.ViewModels;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Windows.Foundation;
using Windows.UI;

namespace SkyVault.App.Views;

public sealed partial class FlightMapPage : Page
{
    public MainViewModel ViewModel => App.ViewModel;

    private const double DragThresholdPixels = 4.5;
    private const int MaxSimultaneousClusterPaths = 5;

    private static readonly Color EmeraldColor = Color.FromArgb(255, 16, 185, 129);
    private static readonly Color CyanColor = Color.FromArgb(255, 56, 189, 248);
    private static readonly Color AmberColor = Color.FromArgb(255, 245, 158, 11);
    private static readonly Color MixedVioletColor = Color.FromArgb(255, 129, 140, 248);
    private static readonly Color DarkInkColor = Color.FromArgb(238, 9, 13, 22);

    private static readonly Color[] SecondaryPathPalette =
    [
        Color.FromArgb(180, 16, 185, 129),
        Color.FromArgb(175, 167, 139, 250),
        Color.FromArgb(175, 245, 158, 11),
        Color.FromArgb(170, 56, 189, 248),
        Color.FromArgb(170, 244, 114, 182)
    ];

    private sealed class ActiveTileVisual
    {
        public required string Key { get; init; }
        public required TelemetryMapStyle Style { get; init; }
        public required int Z { get; init; }
        public required int X { get; init; }
        public required int Y { get; init; }
        public required Image ImageElement { get; init; }
        public bool IsLoaded { get; set; }
        public bool IsFailed { get; set; }
    }

    private sealed class MarkerVisualEntry
    {
        public required FlightMapNode Node { get; set; }
        public required Grid RootElement { get; init; }
        public required Ellipse HaloEllipse { get; init; }
        public required Border CoreBadge { get; init; }
        public double HalfSize { get; init; }
    }

    private sealed class SecondaryAnimatedPath
    {
        public required UnifiedFootageItem Item { get; init; }
        public required DroneTrajectorySummary Trajectory { get; init; }
        public required Polyline CasingLine { get; init; }
        public required Polyline ActiveLine { get; init; }
        public required long StartTick { get; init; }
        public required double DurationMs { get; init; }
        public bool IsComplete { get; set; }
    }

    private readonly bool _isPageConstructed;
    private readonly Dictionary<string, ActiveTileVisual> _tileVisuals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MarkerVisualEntry> _markerVisuals = new(StringComparer.Ordinal);
    private readonly List<SecondaryAnimatedPath> _secondaryPaths = [];
    private readonly DispatcherTimer _hoverLeaveTimer;

    private CancellationTokenSource? _tileSessionCts;
    private CancellationTokenSource? _trajectoryLoadCts;

    private TelemetryMapStyle _mapStyle = TelemetryMapStyle.Satellite;
    private FlightMapSourceFilter _sourceFilter = FlightMapSourceFilter.All;

    private List<UnifiedFootageItem> _allGeolocatedItems = [];
    private List<UnifiedFootageItem> _filteredMappedItems = [];
    private List<FlightMapNode> _visibleNodes = [];
    private bool _hasInitialCameraFit;
    private double _lastClusterZoom = double.NaN;

    // Viewport camera state
    private double _centerLat = -2.5;
    private double _centerLon = 118.0;
    private double _zoom = 4.8;

    // Smooth camera animation state (wheel zoom + fly-to)
    private bool _isCameraAnimating;
    private long _camAnimStartTick;
    private double _camAnimDurationMs = 360.0;
    private double _camStartNx;
    private double _camStartNy;
    private double _camStartZoom;
    private double _camTargetNx;
    private double _camTargetNy;
    private double _camTargetZoom;

    // Pointer pan state
    private bool _isPointerPressed;
    private bool _wasDragged;
    private uint _activePointerId;
    private Point _pointerDownPoint;
    private double _panStartCenterNx;
    private double _panStartCenterNy;

    // Active hovered / pinned flight state
    private FlightMapNode? _activeNode;
    private UnifiedFootageItem? _spotlightItem;
    private bool _isPreviewPinned;
    private bool _isPointerInsideCard;
    private string? _hoveredMarkerKey;
    private readonly List<(UnifiedFootageItem Item, PropertyChangedEventHandler Handler)> _activePreviewPropSubs = [];
    private readonly Dictionary<string, Border> _clusterRowBorders = new(StringComparer.Ordinal);

    // Trajectory animation state
    private DroneTrajectorySummary _heroTrajectory = DroneTrajectorySummary.Empty;
    private bool _isHeroAnimating;
    private long _heroAnimStartTick;
    private double _heroAnimDurationMs = 1100.0;
    private double _heroLastProgress;
    private bool _isPulseActive;
    private double _pulseLat;
    private double _pulseLon;
    private long _pulseStartTick;
    private bool _isTrajectoryFadingOut;
    private long _fadeOutStartTick;
    private bool _isRenderLoopHooked;

    // Drawer hover preview tracking
    private bool _isFlightListOpen;

    public FlightMapPage()
    {
        _hoverLeaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _hoverLeaveTimer.Tick += OnHoverLeaveTimerTick;

        InitializeComponent();
        _isPageConstructed = true;

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
        ActualThemeChanged += OnPageActualThemeChanged;
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.CatalogUpdated -= OnCatalogUpdated;
        ViewModel.CatalogUpdated += OnCatalogUpdated;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.Loc.PropertyChanged -= OnLocalizationPropertyChanged;
        ViewModel.Loc.PropertyChanged += OnLocalizationPropertyChanged;

        UpdateCursorSafe(InputSystemCursorShape.Arrow);
        UpdateLayerLabel();
        UpdateStatusHintPill();

        var (vw, vh) = GetEffectiveViewportSize();
        if (vw > 4 && vh > 4)
        {
            MapViewportGrid.Clip = new RectangleGeometry { Rect = new Rect(0, 0, vw, vh) };
            DrawTacticalGrid(vw, vh);
        }

        ReloadMappedCatalogAndRefresh(autoFitIfFirstTime: true);
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.CatalogUpdated -= OnCatalogUpdated;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.Loc.PropertyChanged -= OnLocalizationPropertyChanged;

        _hoverLeaveTimer.Stop();
        StopRenderLoop();
        CancelTrajectoryLoads();
        UnsubscribeActivePreviewProperties();
        ResetTileSession();
    }

    private void OnPageActualThemeChanged(FrameworkElement sender, object args)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw > 4 && vh > 4)
        {
            DrawTacticalGrid(vw, vh);
        }
    }

    private void OnCatalogUpdated(object? sender, EventArgs e)
    {
        ViewModel.RunOnUi(() =>
        {
            ReloadMappedCatalogAndRefresh(autoFitIfFirstTime: !_hasInitialCameraFit);
        });
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsScanning) or nameof(MainViewModel.IsIndexingFlightCoordinates))
        {
            ViewModel.RunOnUi(UpdateStatusHintPill);
        }
        else if (e.PropertyName == nameof(MainViewModel.SearchQuery))
        {
            ViewModel.RunOnUi(() => ReloadMappedCatalogAndRefresh(autoFitIfFirstTime: false));
        }
    }

    private void OnLocalizationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        ViewModel.RunOnUi(() =>
        {
            UpdateLayerLabel();
            UpdateStatsAndEmptyState();
            UpdateStatusHintPill();
            if (_activeNode is not null)
            {
                PopulatePreviewCard(_activeNode, _spotlightItem);
            }
        });
    }

    // =========================================================================
    // Catalog Filtering, Clustering & Camera Framing
    // =========================================================================

    private void ReloadMappedCatalogAndRefresh(bool autoFitIfFirstTime)
    {
        var master = ViewModel.GetMasterCatalogSnapshot();

        _allGeolocatedItems = FlightMapEngine.FilterMappedItems(
            master,
            FlightMapSourceFilter.All,
            searchQuery: null,
            languageCode: ViewModel.Loc.LanguageCode);

        _filteredMappedItems = FlightMapEngine.FilterMappedItems(
            master,
            _sourceFilter,
            ViewModel.SearchQuery,
            ViewModel.Loc.LanguageCode);

        // Update source filter counts (respecting current search query so numbers match what clicking reveals)
        var searchMatchingAll = FlightMapEngine.FilterMappedItems(
            master,
            FlightMapSourceFilter.All,
            ViewModel.SearchQuery,
            ViewModel.Loc.LanguageCode);

        FilterAllCountText.Text = searchMatchingAll.Count.ToString(CultureInfo.InvariantCulture);
        FilterCloudCountText.Text = searchMatchingAll.Count(i => i.HasCloudCopy).ToString(CultureInfo.InvariantCulture);
        FilterSdCountText.Text = searchMatchingAll.Count(i => i.HasLocalSource).ToString(CultureInfo.InvariantCulture);

        FlightListView.ItemsSource = _filteredMappedItems;
        DrawerFlightCountText.Text = _filteredMappedItems.Count.ToString(CultureInfo.InvariantCulture);

        if (autoFitIfFirstTime && _filteredMappedItems.Count > 0)
        {
            _hasInitialCameraFit = true;
            FitAllMappedFlights(animate: false);
        }
        else
        {
            RebuildClustersAndMarkers(forceRebuild: true);
            ReconcileActivePreviewAfterCatalogChange();
            RefreshMapVisuals(updateTiles: true);
        }

        UpdateStatsAndEmptyState();
        UpdateStatusHintPill();
    }

    private void ReconcileActivePreviewAfterCatalogChange()
    {
        if (_activeNode is null) return;

        string? spotlightKey = _spotlightItem?.UniqueKey ?? _activeNode.PrimaryItem.UniqueKey;
        var matchingNode = _visibleNodes.FirstOrDefault(n =>
            n.Items.Any(i => string.Equals(i.UniqueKey, spotlightKey, StringComparison.Ordinal)));

        if (matchingNode is null)
        {
            ClearActivePreview(animateFadeOut: false);
            return;
        }

        _activeNode = matchingNode;
        _spotlightItem = matchingNode.Items.FirstOrDefault(i =>
            string.Equals(i.UniqueKey, spotlightKey, StringComparison.Ordinal)) ?? matchingNode.PrimaryItem;

        UpdateMarkerSelectionHighlights();
        PopulatePreviewCard(_activeNode, _spotlightItem);
        PositionPreviewCardForNode(_activeNode);
    }

    private void FitAllMappedFlights(bool animate)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw <= 10 || vh <= 10) return;

        var coords = _filteredMappedItems
            .Where(i => i.HasGpsCoordinates)
            .Select(i => (i.Latitude!.Value, i.Longitude!.Value));

        double rightPad = _isFlightListOpen ? 330.0 : 88.0;
        var target = FlightMapEngine.ComputeBoundsFit(
            coords,
            Math.Max(200.0, vw - (rightPad - 88.0)),
            vh,
            paddingPx: 88.0,
            defaultSinglePointZoom: 15.8,
            minZoom: FlightMapEngine.FlightMapMinZoom,
            maxZoom: 17.4);

        if (animate)
        {
            AnimateCameraTo(target.CenterLatitude, target.CenterLongitude, target.Zoom, durationMs: 380.0);
        }
        else
        {
            StopCameraAnimation();
            _centerLat = target.CenterLatitude;
            _centerLon = target.CenterLongitude;
            _zoom = target.Zoom;
            RebuildClustersAndMarkers(forceRebuild: true);
            RefreshMapVisuals(updateTiles: true);
        }
    }

    private void UpdateStatsAndEmptyState()
    {
        var loc = ViewModel.Loc;
        int clipCount = _filteredMappedItems.Count;
        int nodeCount = _visibleNodes.Count;

        MapStatsSubtitleText.Text = clipCount == 0
            ? loc.Format("FlightMapSingleClipStatsFormat", 0)
            : (nodeCount != clipCount
                ? loc.Format("FlightMapStatsFormat", nodeCount, clipCount)
                : loc.Format("FlightMapSingleClipStatsFormat", clipCount));

        bool isEmpty = clipCount == 0;
        EmptyStateOverlay.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;

        if (isEmpty)
        {
            bool hasUnfilteredFlights = _allGeolocatedItems.Count > 0;
            bool hasActiveFilter = _sourceFilter != FlightMapSourceFilter.All || !string.IsNullOrWhiteSpace(ViewModel.SearchQuery);

            if (hasUnfilteredFlights && hasActiveFilter)
            {
                EmptyStateTitleText.Text = loc.FlightMapEmptyFilteredTitle;
                EmptyStateDescText.Text = loc.FlightMapEmptyFilteredDesc;
                EmptyResetFilterBtn.Visibility = Visibility.Visible;
                EmptyGoAccountsBtn.Visibility = Visibility.Collapsed;
            }
            else
            {
                EmptyStateTitleText.Text = loc.FlightMapEmptyTitle;
                EmptyStateDescText.Text = loc.FlightMapEmptyDesc;
                EmptyResetFilterBtn.Visibility = Visibility.Collapsed;
                EmptyGoAccountsBtn.Visibility = Visibility.Visible;
            }
        }
    }

    private void UpdateStatusHintPill()
    {
        var loc = ViewModel.Loc;
        bool busy = ViewModel.IsScanning || ViewModel.IsIndexingFlightCoordinates;

        if (busy)
        {
            IndexingProgressRing.IsActive = true;
            IndexingProgressRing.Visibility = Visibility.Visible;
            HintPillIcon.Visibility = Visibility.Collapsed;
            HintPillText.Text = loc.FlightMapIndexingGps;
            MapHintPill.Visibility = Visibility.Visible;
            return;
        }

        IndexingProgressRing.IsActive = false;
        IndexingProgressRing.Visibility = Visibility.Collapsed;
        HintPillIcon.Visibility = Visibility.Visible;

        if (_filteredMappedItems.Count == 0)
        {
            MapHintPill.Visibility = Visibility.Collapsed;
            return;
        }

        MapHintPill.Visibility = Visibility.Visible;
        if (_isPreviewPinned)
        {
            HintPillIcon.Symbol = VaultSymbol.Pin;
            HintPillText.Text = loc.FlightMapPinnedHint;
        }
        else
        {
            HintPillIcon.Symbol = VaultSymbol.Location;
            HintPillText.Text = loc.FlightMapHoverHint;
        }
    }

    // =========================================================================
    // Viewport Sizing, Tactical Grid & Slippy Tile Engine
    // =========================================================================

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = e.NewSize.Width;
        double h = e.NewSize.Height;
        if (w <= 4 || h <= 4) return;

        MapViewportGrid.Clip = new RectangleGeometry { Rect = new Rect(0, 0, w, h) };
        DrawTacticalGrid(w, h);

        if (!_hasInitialCameraFit && _filteredMappedItems.Count > 0)
        {
            _hasInitialCameraFit = true;
            FitAllMappedFlights(animate: false);
            UpdateStatsAndEmptyState();
            return;
        }

        RebuildClustersAndMarkers(forceRebuild: false);
        RefreshMapVisuals(updateTiles: true);
    }

    private void DrawTacticalGrid(double w, double h)
    {
        TacticalGridCanvas.Children.Clear();
        const double Step = 46.0;
        bool isLight = ActualTheme == ElementTheme.Light;
        TileCanvas.Opacity = isLight ? 0.98 : 0.90;

        var gridBrush = new SolidColorBrush(
            isLight
                ? Color.FromArgb(0x24, 0x02, 0x84, 0xC7)
                : Color.FromArgb(0x16, 0x38, 0xBD, 0xF8));

        for (double x = Step; x < w; x += Step)
        {
            TacticalGridCanvas.Children.Add(new Line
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
            TacticalGridCanvas.Children.Add(new Line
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

    private void RefreshMapVisuals(bool updateTiles)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw <= 4 || vh <= 4) return;

        RepositionMarkerVisuals(vw, vh);
        RenderCurrentTrajectories(vw, vh);

        if (_activeNode is not null && FlightPreviewCard.Visibility == Visibility.Visible)
        {
            PositionPreviewCardForNode(_activeNode);
        }

        var (barW, barLabel) = TelemetryTrajectoryBuilder.ComputeNiceScaleBar(_centerLat, _zoom, maxBarWidthPx: 72.0);
        ScaleBarLine.Width = barW;
        ScaleBarText.Text = barLabel;

        if (updateTiles)
        {
            UpdateSlippyTiles(vw, vh);
        }
    }

    private void UpdateSlippyTiles(double vw, double vh)
    {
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

                if (!entry.IsLoaded)
                {
                    allTargetTilesReady = false;
                }
            }
        }

        var keysToRemove = new List<string>();
        foreach (var kv in _tileVisuals)
        {
            var entry = kv.Value;
            if (entry.Style != _mapStyle || entry.IsFailed)
            {
                keysToRemove.Add(kv.Key);
                continue;
            }

            bool isTargetZoom = entry.Z == targetZ;
            if (!isTargetZoom && (allTargetTilesReady || !entry.IsLoaded || Math.Abs(entry.Z - targetZ) > 3))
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

            if (isTargetZoom && !neededTargetKeys.Contains(kv.Key))
            {
                if (px + tileSizePx < -tileSizePx || px > vw + tileSizePx ||
                    py + tileSizePx < -tileSizePx || py > vh + tileSizePx)
                {
                    keysToRemove.Add(kv.Key);
                    continue;
                }
            }

            entry.ImageElement.Width = tileSizePx + 0.8;
            entry.ImageElement.Height = tileSizePx + 0.8;
            Canvas.SetLeft(entry.ImageElement, px);
            Canvas.SetTop(entry.ImageElement, py);
            Canvas.SetZIndex(entry.ImageElement, isTargetZoom ? 2 : 1);
        }

        foreach (var remKey in keysToRemove)
        {
            if (_tileVisuals.Remove(remKey, out var removed))
            {
                TileCanvas.Children.Remove(removed.ImageElement);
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
                if (ct.IsCancellationRequested || !_tileVisuals.ContainsKey(entry.Key)) return;

                if (bytes is null)
                {
                    entry.IsFailed = true;
                    var (w, h) = GetEffectiveViewportSize();
                    if (w > 4 && h > 4) UpdateSlippyTiles(w, h);
                    return;
                }

                var bmp = await MapTileCacheService.DecodeTileBitmapOnUiAsync(bytes);
                if (ct.IsCancellationRequested || !_tileVisuals.ContainsKey(entry.Key)) return;

                if (bmp is not null)
                {
                    entry.ImageElement.Source = bmp;
                    entry.IsLoaded = true;
                }
                else
                {
                    entry.IsFailed = true;
                }

                var (vw, vh) = GetEffectiveViewportSize();
                if (vw > 4 && vh > 4) UpdateSlippyTiles(vw, vh);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void ResetTileSession()
    {
        var prev = Interlocked.Exchange(ref _tileSessionCts, new CancellationTokenSource());
        prev?.Cancel();
        prev?.Dispose();
        _tileVisuals.Clear();
        TileCanvas.Children.Clear();
    }

    // =========================================================================
    // First-Point Markers & Adaptive Screen-Space Clustering
    // =========================================================================

    private void RebuildClustersAndMarkers(bool forceRebuild)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw <= 4 || vh <= 4) return;

        if (!forceRebuild && !double.IsNaN(_lastClusterZoom) && Math.Abs(_zoom - _lastClusterZoom) < 0.22)
        {
            RepositionMarkerVisuals(vw, vh);
            return;
        }

        _lastClusterZoom = _zoom;
        _visibleNodes = FlightMapEngine.BuildScreenClusters(
            _filteredMappedItems,
            _centerLat,
            _centerLon,
            _zoom,
            vw,
            vh,
            baseClusterRadiusPx: 32.0);

        var nextKeys = new HashSet<string>(_visibleNodes.Select(n => n.NodeKey), StringComparer.Ordinal);

        // Remove stale marker visuals
        var toRemove = _markerVisuals.Keys.Where(k => !nextKeys.Contains(k)).ToList();
        foreach (var k in toRemove)
        {
            if (_markerVisuals.Remove(k, out var removed))
            {
                MarkerCanvas.Children.Remove(removed.RootElement);
            }
        }

        // Create or update markers
        foreach (var node in _visibleNodes)
        {
            if (_markerVisuals.TryGetValue(node.NodeKey, out var existing))
            {
                existing.Node = node;
                existing.RootElement.Tag = node;
            }
            else
            {
                var created = CreateMarkerVisual(node);
                _markerVisuals[node.NodeKey] = created;
                MarkerCanvas.Children.Add(created.RootElement);
            }
        }

        // Update active node reference cleanly if zoom split or merged its cluster
        if (_activeNode is not null && !_markerVisuals.ContainsKey(_activeNode.NodeKey))
        {
            string? targetKey = _spotlightItem?.UniqueKey ?? _activeNode.PrimaryItem.UniqueKey;
            var reconciled = _visibleNodes.FirstOrDefault(n =>
                n.Items.Any(i => string.Equals(i.UniqueKey, targetKey, StringComparison.Ordinal)));
            if (reconciled is not null)
            {
                _activeNode = reconciled;
                if (FlightPreviewCard.Visibility == Visibility.Visible)
                {
                    PopulatePreviewCard(_activeNode, _spotlightItem);
                    PositionPreviewCardForNode(_activeNode);
                }
            }
        }

        RepositionMarkerVisuals(vw, vh);
        UpdateMarkerSelectionHighlights();
        UpdateStatsAndEmptyState();
    }

    private MarkerVisualEntry CreateMarkerVisual(FlightMapNode node)
    {
        Color accent = GetNodeAccentColor(node.SourceCategory);
        bool isCluster = node.IsCluster;
        double hitSize = isCluster ? 42.0 : 30.0;

        var root = new Grid
        {
            Width = hitSize,
            Height = hitSize,
            Background = new SolidColorBrush(Colors.Transparent),
            Tag = node
        };

        var halo = new Ellipse
        {
            Width = isCluster ? 38.0 : 24.0,
            Height = isCluster ? 38.0 : 24.0,
            Fill = new SolidColorBrush(Color.FromArgb(46, accent.R, accent.G, accent.B)),
            Stroke = new SolidColorBrush(Color.FromArgb(145, accent.R, accent.G, accent.B)),
            StrokeThickness = 1.2,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };

        Border coreBadge;
        if (isCluster)
        {
            string countText = node.Count > 99 ? "99+" : node.Count.ToString(CultureInfo.InvariantCulture);
            coreBadge = new Border
            {
                MinWidth = 26,
                Height = 26,
                Padding = new Thickness(6, 0, 6, 0),
                CornerRadius = new CornerRadius(13),
                Background = new SolidColorBrush(DarkInkColor),
                BorderBrush = new SolidColorBrush(accent),
                BorderThickness = new Thickness(2.2),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = countText,
                    FontSize = 11,
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    Foreground = new SolidColorBrush(Colors.White),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }
        else
        {
            coreBadge = new Border
            {
                Width = 15,
                Height = 15,
                CornerRadius = new CornerRadius(7.5),
                Background = new SolidColorBrush(accent),
                BorderBrush = new SolidColorBrush(Colors.White),
                BorderThickness = new Thickness(2.2),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Child = node.HasAnyTrajectory
                    ? new Ellipse
                    {
                        Width = 4.5,
                        Height = 4.5,
                        Fill = new SolidColorBrush(DarkInkColor),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                    : null
            };
        }

        root.Children.Add(halo);
        root.Children.Add(coreBadge);

        root.PointerEntered += OnMarkerPointerEntered;
        root.PointerExited += OnMarkerPointerExited;
        root.Tapped += OnMarkerTapped;
        root.DoubleTapped += OnMarkerDoubleTapped;

        return new MarkerVisualEntry
        {
            Node = node,
            RootElement = root,
            HaloEllipse = halo,
            CoreBadge = coreBadge,
            HalfSize = hitSize * 0.5
        };
    }

    private void RepositionMarkerVisuals(double vw, double vh)
    {
        const double OffscreenMargin = 48.0;

        foreach (var entry in _markerVisuals.Values)
        {
            var (px, py) = TelemetryTrajectoryBuilder.ProjectToViewport(
                entry.Node.AnchorLatitude,
                entry.Node.AnchorLongitude,
                _centerLat,
                _centerLon,
                _zoom,
                vw,
                vh);

            bool inBounds = px >= -OffscreenMargin && px <= vw + OffscreenMargin &&
                            py >= -OffscreenMargin && py <= vh + OffscreenMargin;

            entry.RootElement.Visibility = inBounds ? Visibility.Visible : Visibility.Collapsed;
            if (inBounds)
            {
                Canvas.SetLeft(entry.RootElement, px - entry.HalfSize);
                Canvas.SetTop(entry.RootElement, py - entry.HalfSize);
            }
        }
    }

    private void UpdateMarkerSelectionHighlights()
    {
        string? activeKey = _activeNode?.NodeKey;

        foreach (var entry in _markerVisuals.Values)
        {
            bool isActive = string.Equals(entry.Node.NodeKey, activeKey, StringComparison.Ordinal);
            bool isHovered = string.Equals(entry.Node.NodeKey, _hoveredMarkerKey, StringComparison.Ordinal);

            Color accent = GetNodeAccentColor(entry.Node.SourceCategory);
            Canvas.SetZIndex(entry.RootElement, isActive ? 30 : (entry.Node.IsCluster ? 14 : 10));

            if (isActive || isHovered)
            {
                entry.HaloEllipse.Fill = new SolidColorBrush(Color.FromArgb(92, accent.R, accent.G, accent.B));
                entry.HaloEllipse.Stroke = new SolidColorBrush(Colors.White);
                entry.HaloEllipse.StrokeThickness = 1.6;
                CompositionMotionHelper.AnimateCardScale(entry.RootElement, isActive ? 1.28f : 1.18f);
            }
            else
            {
                entry.HaloEllipse.Fill = new SolidColorBrush(Color.FromArgb(46, accent.R, accent.G, accent.B));
                entry.HaloEllipse.Stroke = new SolidColorBrush(Color.FromArgb(145, accent.R, accent.G, accent.B));
                entry.HaloEllipse.StrokeThickness = 1.2;
                CompositionMotionHelper.AnimateCardScale(entry.RootElement, 1.0f);
            }
        }
    }

    private static Color GetNodeAccentColor(FlightNodeSourceCategory category) => category switch
    {
        FlightNodeSourceCategory.SyncedBoth => EmeraldColor,
        FlightNodeSourceCategory.CloudOnly => CyanColor,
        FlightNodeSourceCategory.MemoryCardOnly => AmberColor,
        _ => MixedVioletColor
    };

    // =========================================================================
    // Marker Hover, Pinning & Related Footage Preview Card
    // =========================================================================

    private void OnMarkerPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FlightMapNode node }) return;

        _hoveredMarkerKey = node.NodeKey;
        _hoverLeaveTimer.Stop();
        UpdateCursorSafe(InputSystemCursorShape.Hand);

        if (!_isPreviewPinned)
        {
            if (_activeNode?.NodeKey != node.NodeKey)
            {
                ActivateNodePreview(node, pinned: false);
            }
            else if (_isTrajectoryFadingOut)
            {
                _isTrajectoryFadingOut = false;
                TrajectoryCanvas.Opacity = 1.0;
            }
        }

        UpdateMarkerSelectionHighlights();
    }

    private void OnMarkerPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FlightMapNode node } &&
            string.Equals(_hoveredMarkerKey, node.NodeKey, StringComparison.Ordinal))
        {
            _hoveredMarkerKey = null;
        }

        if (!_isPointerPressed)
        {
            UpdateCursorSafe(InputSystemCursorShape.Arrow);
        }

        UpdateMarkerSelectionHighlights();

        if (!_isPreviewPinned && !_isPointerInsideCard)
        {
            _hoverLeaveTimer.Stop();
            _hoverLeaveTimer.Start();
        }
    }

    private void OnMarkerTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FlightMapNode node }) return;
        e.Handled = true;
        _hoverLeaveTimer.Stop();

        if (node.IsCluster && node.CanZoomToSeparate)
        {
            var (vw, vh) = GetEffectiveViewportSize();
            var coords = node.Items
                .Where(i => i.HasGpsCoordinates)
                .Select(i => (i.Latitude!.Value, i.Longitude!.Value));

            var fit = FlightMapEngine.ComputeBoundsFit(
                coords,
                vw,
                vh,
                paddingPx: 120.0,
                defaultSinglePointZoom: Math.Min(FlightMapEngine.FlightMapMaxZoom, _zoom + 2.2),
                minZoom: Math.Min(FlightMapEngine.FlightMapMaxZoom, _zoom + 1.6),
                maxZoom: 18.4);

            ClearActivePreview(animateFadeOut: true);
            AnimateCameraTo(fit.CenterLatitude, fit.CenterLongitude, fit.Zoom, durationMs: 360.0);
            return;
        }

        ActivateNodePreview(node, pinned: true);
        UpdateStatusHintPill();
    }

    private void OnMarkerDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FlightMapNode node }) return;
        e.Handled = true;

        if (!node.IsCluster)
        {
            OpenFootageInViewer(node.PrimaryItem, _filteredMappedItems);
        }
    }

    private void OnPreviewCardSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_activeNode is not null && FlightPreviewCard.Visibility == Visibility.Visible)
        {
            PositionPreviewCardForNode(_activeNode);
        }
    }

    private void OnInteractiveHandPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        UpdateCursorSafe(InputSystemCursorShape.Hand);
    }

    private void OnInteractiveHandPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPointerPressed && _hoveredMarkerKey is null)
        {
            UpdateCursorSafe(InputSystemCursorShape.Arrow);
        }
    }

    private void OnPreviewCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInsideCard = true;
        _hoverLeaveTimer.Stop();
    }

    private void OnPreviewCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInsideCard = false;
        if (!_isPreviewPinned && _hoveredMarkerKey is null)
        {
            _hoverLeaveTimer.Stop();
            _hoverLeaveTimer.Start();
        }
    }

    private void OnHoverLeaveTimerTick(object? sender, object e)
    {
        _hoverLeaveTimer.Stop();
        if (!_isPreviewPinned && !_isPointerInsideCard && _hoveredMarkerKey is null)
        {
            ClearActivePreview(animateFadeOut: true);
        }
    }

    private void ActivateNodePreview(FlightMapNode node, bool pinned, UnifiedFootageItem? preferredSpotlight = null)
    {
        _hoverLeaveTimer.Stop();
        _isTrajectoryFadingOut = false;
        TrajectoryCanvas.Opacity = 1.0;

        _activeNode = node;
        _isPreviewPinned = pinned;
        _spotlightItem = preferredSpotlight ?? node.PrimaryItem;

        // Start takeoff pulse ring at the active anchor / spotlight first point
        _pulseLat = _spotlightItem.Latitude ?? node.AnchorLatitude;
        _pulseLon = _spotlightItem.Longitude ?? node.AnchorLongitude;
        _pulseStartTick = Environment.TickCount64;
        _isPulseActive = true;

        PopulatePreviewCard(node, _spotlightItem);
        PositionPreviewCardForNode(node);

        CompositionMotionHelper.SetFloatingVisibleAnimated(
            FlightPreviewCard,
            shouldShow: true,
            offsetX: 0f,
            offsetY: 10f,
            hiddenScale: 0.96f,
            enterDurationMs: 185,
            exitDurationMs: 145);

        UpdateMarkerSelectionHighlights();
        UpdateStatusHintPill();
        EnsureRenderLoopRunning();

        _ = LoadAndAnimateTrajectoriesForNodeAsync(node, _spotlightItem);
    }

    private void ClearActivePreview(bool animateFadeOut)
    {
        _hoverLeaveTimer.Stop();
        CancelTrajectoryLoads();
        UnsubscribeActivePreviewProperties();

        _activeNode = null;
        _spotlightItem = null;
        _isPreviewPinned = false;
        _isPointerInsideCard = false;
        _isPulseActive = false;

        CompositionMotionHelper.SetFloatingVisibleAnimated(
            FlightPreviewCard,
            shouldShow: false,
            offsetX: 0f,
            offsetY: 8f,
            hiddenScale: 0.96f,
            enterDurationMs: 185,
            exitDurationMs: 145);

        UpdateMarkerSelectionHighlights();
        UpdateStatusHintPill();

        if (animateFadeOut && (_heroTrajectory.HasValidCoordinates || _secondaryPaths.Count > 0 || TakeoffPulseRing.Visibility == Visibility.Visible))
        {
            _isTrajectoryFadingOut = true;
            _fadeOutStartTick = Environment.TickCount64;
            EnsureRenderLoopRunning();
        }
        else
        {
            ClearTrajectoryVisualsImmediate();
        }
    }

    private void PopulatePreviewCard(FlightMapNode node, UnifiedFootageItem? spotlight)
    {
        UnsubscribeActivePreviewProperties();
        _clusterRowBorders.Clear();

        var loc = ViewModel.Loc;
        var primary = spotlight ?? node.PrimaryItem;

        if (!node.IsCluster)
        {
            SingleFootagePreviewPanel.Visibility = Visibility.Visible;
            ClusterFootagePreviewPanel.Visibility = Visibility.Collapsed;
            CloseSinglePinnedBtn.Visibility = _isPreviewPinned ? Visibility.Visible : Visibility.Collapsed;

            BindSingleFootageCard(primary);
            SubscribePreviewItemChanges(primary, () =>
            {
                if (_activeNode is not null && !_activeNode.IsCluster && _activeNode.PrimaryItem.UniqueKey == primary.UniqueKey)
                {
                    BindSingleFootageCard(primary);
                }
            });
        }
        else
        {
            SingleFootagePreviewPanel.Visibility = Visibility.Collapsed;
            ClusterFootagePreviewPanel.Visibility = Visibility.Visible;
            CloseClusterPinnedBtn.Visibility = _isPreviewPinned ? Visibility.Visible : Visibility.Collapsed;
            ZoomClusterBtn.Visibility = node.CanZoomToSeparate ? Visibility.Visible : Visibility.Collapsed;

            string locTitle = node.Items
                .Select(i => i.LocationName)
                .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
                ?? FormatLatLonLabel(node.AnchorLatitude, node.AnchorLongitude);

            ClusterLocationText.Text = locTitle;
            ClusterCountSubtitleText.Text = loc.Format("FlightMapClusterCountFormat", node.Count);

            ClusterItemsStack.Children.Clear();
            foreach (var item in node.Items)
            {
                var row = BuildClusterFootageRow(item, isSpotlight: item.UniqueKey == primary.UniqueKey);
                _clusterRowBorders[item.UniqueKey] = row;
                ClusterItemsStack.Children.Add(row);
            }

            UpdateClusterTelemetryBanner(primary, isLoading: primary.HasSrt && ViewModel.TryGetCachedFlightTrajectory(primary) is null);
        }
    }

    private void BindSingleFootageCard(UnifiedFootageItem item)
    {
        var loc = ViewModel.Loc;
        SingleFileNameText.Text = item.FileName;

        string captureDate = item.CaptureTimeLocal.ToString("dd MMM yyyy • HH:mm", loc.CurrentCulture);
        SingleDateSizeText.Text = $"{captureDate}  •  {item.FormattedSize}";

        SingleResolutionBadgeText.Text = item.HasSidecarBadge
            ? $"{item.ResolutionBadge} • {item.SidecarBadgeText}"
            : item.ResolutionBadge;

        if (!string.IsNullOrWhiteSpace(item.FormattedDuration))
        {
            SingleDurationText.Text = item.FormattedDuration;
            SingleDurationPill.Visibility = Visibility.Visible;
        }
        else
        {
            SingleDurationPill.Visibility = Visibility.Collapsed;
        }

        SingleSyncStatusIcon.Status = item.SyncStatus;
        SingleSyncStatusIcon.IsRemovable = item.IsRemovableSource;
        SingleSyncStatusIcon.CloudEmail = item.CloudAccountEmail;

        SingleLocationText.Text = item.HasLocation
            ? item.LocationName!
            : FormatLatLonLabel(item.Latitude ?? 0, item.Longitude ?? 0);

        SetImageSourceSafe(SingleThumbnailImage, item.EffectiveThumbnailPath, decodeWidth: 360);

        var cached = ViewModel.TryGetCachedFlightTrajectory(item);
        if (cached is not null)
        {
            ApplySingleTrajectoryStats(cached);
        }
        else if (item.HasSrt)
        {
            SingleTrajectoryLoadingPanel.Visibility = Visibility.Visible;
            SingleTrajectoryStatsPanel.Visibility = Visibility.Collapsed;
            SingleNoTrajectoryText.Visibility = Visibility.Collapsed;
            FocusSingleTrajectoryBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            SingleTrajectoryLoadingPanel.Visibility = Visibility.Collapsed;
            SingleTrajectoryStatsPanel.Visibility = Visibility.Collapsed;
            SingleNoTrajectoryText.Visibility = Visibility.Visible;
            FocusSingleTrajectoryBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplySingleTrajectoryStats(DroneTrajectorySummary trajectory)
    {
        var loc = ViewModel.Loc;
        SingleTrajectoryLoadingPanel.Visibility = Visibility.Collapsed;

        if (!trajectory.HasValidCoordinates)
        {
            SingleTrajectoryStatsPanel.Visibility = Visibility.Collapsed;
            SingleNoTrajectoryText.Visibility = Visibility.Visible;
            FocusSingleTrajectoryBtn.Visibility = Visibility.Collapsed;
            return;
        }

        SingleNoTrajectoryText.Visibility = Visibility.Collapsed;
        SingleTrajectoryStatsPanel.Visibility = Visibility.Visible;
        FocusSingleTrajectoryBtn.Visibility = trajectory.SpanMeters >= 4.0 ? Visibility.Visible : Visibility.Collapsed;

        string distText = FlightMapEngine.FormatDistanceCompact(trajectory.TotalPathLengthMeters, loc.IsIndonesian);
        SinglePathDistanceText.Text = trajectory.TotalPathLengthMeters >= 2.0
            ? loc.Format("FlightMapPathLengthFormat", distText)
            : distText;

        double? maxAlt = FlightMapEngine.ComputeMaxRelativeAltitude(trajectory);
        if (maxAlt.HasValue && maxAlt.Value > 0.5)
        {
            SingleMaxAltSeparator.Visibility = Visibility.Visible;
            SingleMaxAltText.Visibility = Visibility.Visible;
            SingleMaxAltText.Text = loc.Format("FlightMapMaxAltFormat", maxAlt.Value);
        }
        else
        {
            SingleMaxAltSeparator.Visibility = Visibility.Collapsed;
            SingleMaxAltText.Visibility = Visibility.Collapsed;
        }
    }

    private Border BuildClusterFootageRow(UnifiedFootageItem item, bool isSpotlight)
    {
        var loc = ViewModel.Loc;
        var rowGrid = new Grid { ColumnSpacing = 9 };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Thumbnail box
        var thumbGrid = new Grid
        {
            Height = 44,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.FromArgb(140, 8, 12, 22))
        };
        thumbGrid.Children.Add(new VaultIcon
        {
            Symbol = VaultSymbol.Video,
            FontSize = 14,
            Opacity = 0.3,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });

        var thumbImg = new Image { Stretch = Stretch.UniformToFill };
        SetImageSourceSafe(thumbImg, item.EffectiveThumbnailPath, decodeWidth: 160);
        thumbGrid.Children.Add(thumbImg);

        if (!string.IsNullOrWhiteSpace(item.FormattedDuration))
        {
            thumbGrid.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 3, 3),
                Padding = new Thickness(4, 1, 4, 1),
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(Color.FromArgb(200, 9, 13, 22)),
                Child = new TextBlock
                {
                    Text = item.FormattedDuration,
                    FontSize = 9,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Colors.White)
                }
            });
        }

        Grid.SetColumn(thumbGrid, 0);
        rowGrid.Children.Add(thumbGrid);

        // Info stack
        var infoStack = new StackPanel { Spacing = 1.5, VerticalAlignment = VerticalAlignment.Center };
        infoStack.Children.Add(new TextBlock
        {
            Text = item.FileName,
            FontSize = 11.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        string dateLine = item.CaptureTimeLocal.ToString("dd MMM yyyy • HH:mm", loc.CurrentCulture);
        infoStack.Children.Add(new TextBlock
        {
            Text = $"{dateLine} • {item.ResolutionBadge}",
            FontSize = 10,
            Opacity = 0.78,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        if (item.HasSrt)
        {
            var cachedTraj = ViewModel.TryGetCachedFlightTrajectory(item);
            string srtMeta = cachedTraj is { HasValidCoordinates: true }
                ? loc.Format("FlightMapPathLengthFormat", FlightMapEngine.FormatDistanceCompact(cachedTraj.TotalPathLengthMeters, loc.IsIndonesian))
                : "SRT";
            infoStack.Children.Add(new TextBlock
            {
                Text = srtMeta,
                FontSize = 10,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(CyanColor),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }

        Grid.SetColumn(infoStack, 1);
        rowGrid.Children.Add(infoStack);

        var syncIcon = new SyncStatusIcon
        {
            Status = item.SyncStatus,
            IsRemovable = item.IsRemovableSource,
            CloudEmail = item.CloudAccountEmail,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(syncIcon, 2);
        rowGrid.Children.Add(syncIcon);

        var rowBorder = new Border
        {
            Padding = new Thickness(7, 6, 8, 6),
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Tag = item,
            Child = rowGrid
        };
        ApplyClusterRowVisualState(rowBorder, isSpotlight);

        rowBorder.PointerEntered += OnClusterRowPointerEntered;
        rowBorder.Tapped += OnClusterRowTapped;

        SubscribePreviewItemChanges(item, () => SetImageSourceSafe(thumbImg, item.EffectiveThumbnailPath, decodeWidth: 160));
        return rowBorder;
    }

    private void ApplyClusterRowVisualState(Border rowBorder, bool isSpotlight)
    {
        if (isSpotlight)
        {
            rowBorder.Background = new SolidColorBrush(Color.FromArgb(46, 56, 189, 248));
            rowBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(170, 56, 189, 248));
        }
        else
        {
            bool isLight = ActualTheme == ElementTheme.Light;
            rowBorder.Background = new SolidColorBrush(
                isLight
                    ? Color.FromArgb(220, 241, 245, 249)
                    : Color.FromArgb(72, 30, 41, 59));
            rowBorder.BorderBrush = new SolidColorBrush(Colors.Transparent);
        }
    }

    private void OnClusterRowPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        UpdateCursorSafe(InputSystemCursorShape.Hand);
        if (sender is not Border { Tag: UnifiedFootageItem item } || _activeNode is null) return;
        if (_spotlightItem?.UniqueKey == item.UniqueKey) return;

        _spotlightItem = item;
        foreach (var kv in _clusterRowBorders)
        {
            ApplyClusterRowVisualState(kv.Value, string.Equals(kv.Key, item.UniqueKey, StringComparison.Ordinal));
        }

        _pulseLat = item.Latitude ?? _activeNode.AnchorLatitude;
        _pulseLon = item.Longitude ?? _activeNode.AnchorLongitude;
        _pulseStartTick = Environment.TickCount64;
        _isPulseActive = true;

        _ = LoadAndAnimateTrajectoriesForNodeAsync(_activeNode, item);
    }

    private void OnClusterRowTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not Border { Tag: UnifiedFootageItem item }) return;
        e.Handled = true;
        IReadOnlyList<UnifiedFootageItem> playlist = _activeNode is not null
            ? _activeNode.Items
            : _filteredMappedItems;
        OpenFootageInViewer(item, playlist);
    }

    private void UpdateClusterTelemetryBanner(UnifiedFootageItem spotlight, bool isLoading, DroneTrajectorySummary? loaded = null)
    {
        var loc = ViewModel.Loc;
        ClusterTrajectoryLoadingPanel.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        ClusterTrajectorySummaryText.Visibility = isLoading ? Visibility.Collapsed : Visibility.Visible;

        if (isLoading) return;

        if (loaded is { HasValidCoordinates: true })
        {
            string dist = FlightMapEngine.FormatDistanceCompact(loaded.TotalPathLengthMeters, loc.IsIndonesian);
            double? maxAlt = FlightMapEngine.ComputeMaxRelativeAltitude(loaded);
            string altSuffix = maxAlt.HasValue && maxAlt.Value > 0.5
                ? $"  •  {loc.Format("FlightMapMaxAltFormat", maxAlt.Value)}"
                : string.Empty;
            ClusterTrajectorySummaryText.Text = $"{spotlight.FileName}  •  {dist}{altSuffix}";
        }
        else
        {
            ClusterTrajectorySummaryText.Text = $"{spotlight.FileName}  •  {loc.FlightMapNoTrajectoryNote}";
        }
    }

    private void PositionPreviewCardForNode(FlightMapNode node)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw <= 40 || vh <= 40) return;

        var (anchorX, anchorY) = TelemetryTrajectoryBuilder.ProjectToViewport(
            node.AnchorLatitude,
            node.AnchorLongitude,
            _centerLat,
            _centerLon,
            _zoom,
            vw,
            vh);

        double cardW = FlightPreviewCard.ActualWidth > 40 ? FlightPreviewCard.ActualWidth : 334.0;
        double estH = node.IsCluster
            ? Math.Min(410.0, 128.0 + (Math.Min(node.Count, 4) * 64.0))
            : 342.0;
        double cardH = FlightPreviewCard.ActualHeight > 40 ? FlightPreviewCard.ActualHeight : estH;

        double rightLimitW = _isFlightListOpen ? Math.Max(380.0, vw - 322.0) : vw;

        var placement = FlightMapEngine.ComputePopoverPlacement(
            anchorX,
            anchorY,
            cardW,
            cardH,
            rightLimitW,
            vh,
            topSafeMargin: 72.0,
            bottomSafeMargin: 60.0,
            sideSafeMargin: 16.0,
            pinGapPx: node.IsCluster ? 26.0 : 20.0);

        Canvas.SetLeft(FlightPreviewCard, placement.Left);
        Canvas.SetTop(FlightPreviewCard, placement.Top);
    }

    private void SubscribePreviewItemChanges(UnifiedFootageItem item, Action onChanged)
    {
        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName is nameof(UnifiedFootageItem.ThumbnailPath)
                or nameof(UnifiedFootageItem.EffectiveThumbnailPath)
                or nameof(UnifiedFootageItem.LocationName)
                or nameof(UnifiedFootageItem.SyncStatus))
            {
                ViewModel.RunOnUi(onChanged);
            }
        };
        item.PropertyChanged += handler;
        _activePreviewPropSubs.Add((item, handler));
    }

    private void UnsubscribeActivePreviewProperties()
    {
        foreach (var (item, handler) in _activePreviewPropSubs)
        {
            item.PropertyChanged -= handler;
        }
        _activePreviewPropSubs.Clear();
    }

    // =========================================================================
    // Asynchronous Trajectory Loading & Smooth 60fps Path Reveal Animation
    // =========================================================================

    private async Task LoadAndAnimateTrajectoriesForNodeAsync(FlightMapNode node, UnifiedFootageItem spotlight)
    {
        CancelTrajectoryLoads();
        var cts = new CancellationTokenSource();
        _trajectoryLoadCts = cts;
        var ct = cts.Token;

        string expectedNodeKey = node.NodeKey;
        string expectedSpotlightKey = spotlight.UniqueKey;

        try
        {
            // Instant hit check for zero-latency hero animation
            var cachedHero = ViewModel.TryGetCachedFlightTrajectory(spotlight);
            if (cachedHero is not null)
            {
                StartHeroTrajectoryAnimation(cachedHero, spotlight);
                if (!node.IsCluster)
                {
                    ApplySingleTrajectoryStats(cachedHero);
                }
                else
                {
                    UpdateClusterTelemetryBanner(spotlight, isLoading: false, loaded: cachedHero);
                }
            }
            else if (spotlight.HasSrt)
            {
                ClearHeroPolylinesOnly();
                if (!node.IsCluster)
                {
                    SingleTrajectoryLoadingPanel.Visibility = Visibility.Visible;
                    SingleTrajectoryStatsPanel.Visibility = Visibility.Collapsed;
                    SingleNoTrajectoryText.Visibility = Visibility.Collapsed;
                }
                else
                {
                    UpdateClusterTelemetryBanner(spotlight, isLoading: true);
                }

                var loadedHero = await Task.Run(() => ViewModel.GetOrLoadFlightTrajectoryAsync(spotlight, ct), ct);
                if (ct.IsCancellationRequested || _activeNode?.NodeKey != expectedNodeKey || _spotlightItem?.UniqueKey != expectedSpotlightKey)
                {
                    return;
                }

                StartHeroTrajectoryAnimation(loadedHero, spotlight);
                if (!node.IsCluster)
                {
                    ApplySingleTrajectoryStats(loadedHero);
                }
                else
                {
                    UpdateClusterTelemetryBanner(spotlight, isLoading: false, loaded: loadedHero);
                }
            }
            else
            {
                ClearHeroPolylinesOnly();
                if (!node.IsCluster)
                {
                    ApplySingleTrajectoryStats(DroneTrajectorySummary.Empty);
                }
                else
                {
                    UpdateClusterTelemetryBanner(spotlight, isLoading: false, loaded: null);
                }
            }

            // Load & gently animate secondary cluster trajectories in background (if cluster)
            ClearSecondaryTrajectories();
            if (!node.IsCluster) return;

            var siblingCandidates = node.Items
                .Where(i => i.HasSrt && !string.Equals(i.UniqueKey, spotlight.UniqueKey, StringComparison.Ordinal))
                .Take(MaxSimultaneousClusterPaths)
                .ToList();

            if (siblingCandidates.Count == 0) return;

            var loadedSiblings = new List<(UnifiedFootageItem Item, DroneTrajectorySummary Trajectory)>();
            foreach (var sib in siblingCandidates)
            {
                if (ct.IsCancellationRequested) return;
                var traj = ViewModel.TryGetCachedFlightTrajectory(sib)
                           ?? await Task.Run(() => ViewModel.GetOrLoadFlightTrajectoryAsync(sib, ct), ct);
                if (traj.HasValidCoordinates)
                {
                    loadedSiblings.Add((sib, traj));
                }
            }

            if (ct.IsCancellationRequested || _activeNode?.NodeKey != expectedNodeKey || _spotlightItem?.UniqueKey != expectedSpotlightKey)
            {
                return;
            }

            AddSecondaryAnimatedTrajectories(loadedSiblings);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (!ct.IsCancellationRequested && _activeNode?.NodeKey == expectedNodeKey)
            {
                if (!node.IsCluster)
                {
                    ApplySingleTrajectoryStats(DroneTrajectorySummary.Empty);
                }
                else
                {
                    UpdateClusterTelemetryBanner(spotlight, isLoading: false, loaded: null);
                }
            }
        }
    }

    private void StartHeroTrajectoryAnimation(DroneTrajectorySummary trajectory, UnifiedFootageItem spotlight)
    {
        _isTrajectoryFadingOut = false;
        TrajectoryCanvas.Opacity = 1.0;

        _heroTrajectory = trajectory ?? DroneTrajectorySummary.Empty;
        if (!_heroTrajectory.HasValidCoordinates)
        {
            ClearHeroPolylinesOnly();
            return;
        }

        var home = _heroTrajectory.Points[0];
        _pulseLat = home.Latitude;
        _pulseLon = home.Longitude;
        _pulseStartTick = Environment.TickCount64;
        _isPulseActive = true;

        _heroAnimStartTick = Environment.TickCount64;
        _heroAnimDurationMs = FlightMapEngine.ComputeFlightRevealDurationMs(_heroTrajectory);
        _heroLastProgress = 0.0;
        _isHeroAnimating = true;

        HeroGhostPolyline.Opacity = 0.0;
        HeroGhostCasingPolyline.Opacity = 0.0;
        LandingEndDot.Visibility = Visibility.Collapsed;
        LandingEndDot.Opacity = 0.0;

        EnsureRenderLoopRunning();
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw > 4 && vh > 4)
        {
            RenderCurrentTrajectories(vw, vh);
        }
    }

    private void AddSecondaryAnimatedTrajectories(List<(UnifiedFootageItem Item, DroneTrajectorySummary Trajectory)> siblings)
    {
        ClearSecondaryTrajectories();
        long baseTick = Environment.TickCount64;

        for (int i = 0; i < siblings.Count; i++)
        {
            var (item, traj) = siblings[i];
            Color color = SecondaryPathPalette[i % SecondaryPathPalette.Length];

            var casing = new Polyline
            {
                Stroke = new SolidColorBrush(Color.FromArgb(120, 5, 10, 20)),
                StrokeThickness = 4.2,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            var active = new Polyline
            {
                Stroke = new SolidColorBrush(color),
                StrokeThickness = 2.2,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };

            SecondaryTrajectoryCanvas.Children.Add(casing);
            SecondaryTrajectoryCanvas.Children.Add(active);

            _secondaryPaths.Add(new SecondaryAnimatedPath
            {
                Item = item,
                Trajectory = traj,
                CasingLine = casing,
                ActiveLine = active,
                StartTick = baseTick + (i * 75L),
                DurationMs = Math.Clamp(FlightMapEngine.ComputeFlightRevealDurationMs(traj) * 0.9, 750.0, 1550.0)
            });
        }

        if (_secondaryPaths.Count > 0)
        {
            EnsureRenderLoopRunning();
        }
    }

    private void ClearSecondaryTrajectories()
    {
        _secondaryPaths.Clear();
        SecondaryTrajectoryCanvas.Children.Clear();
    }

    private void ClearHeroPolylinesOnly()
    {
        _heroTrajectory = DroneTrajectorySummary.Empty;
        _isHeroAnimating = false;
        _heroLastProgress = 0.0;

        HeroGhostCasingPolyline.Points.Clear();
        HeroGhostPolyline.Points.Clear();
        HeroGlowPolyline.Points.Clear();
        HeroCasingPolyline.Points.Clear();
        HeroActivePolyline.Points.Clear();

        LandingEndDot.Visibility = Visibility.Collapsed;
        AnimatedDroneMarker.Visibility = Visibility.Collapsed;
    }

    private void ClearTrajectoryVisualsImmediate()
    {
        _isTrajectoryFadingOut = false;
        _isPulseActive = false;
        TrajectoryCanvas.Opacity = 1.0;
        TakeoffPulseRing.Visibility = Visibility.Collapsed;
        ClearHeroPolylinesOnly();
        ClearSecondaryTrajectories();
    }

    private void CancelTrajectoryLoads()
    {
        var prev = Interlocked.Exchange(ref _trajectoryLoadCts, null);
        prev?.Cancel();
        prev?.Dispose();
    }

    // =========================================================================
    // Unified 60fps CompositionTarget.Rendering Animation Loop
    // =========================================================================

    private void EnsureRenderLoopRunning()
    {
        if (_isRenderLoopHooked) return;
        _isRenderLoopHooked = true;
        CompositionTarget.Rendering += OnAnimationFrameTick;
    }

    private void StopRenderLoop()
    {
        if (!_isRenderLoopHooked) return;
        _isRenderLoopHooked = false;
        CompositionTarget.Rendering -= OnAnimationFrameTick;
    }

    private void OnAnimationFrameTick(object? sender, object e)
    {
        long now = Environment.TickCount64;
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw <= 4 || vh <= 4)
        {
            StopRenderLoop();
            return;
        }

        bool cameraMoved = false;

        // 1. Smooth camera fly-to / smooth wheel zoom interpolation
        if (_isCameraAnimating)
        {
            double rawT = Math.Clamp((now - _camAnimStartTick) / Math.Max(1.0, _camAnimDurationMs), 0.0, 1.0);
            double inv = 1.0 - rawT;
            double eased = 1.0 - (inv * inv * inv);

            double nx = _camStartNx + ((_camTargetNx - _camStartNx) * eased);
            double ny = _camStartNy + ((_camTargetNy - _camStartNy) * eased);
            _zoom = _camStartZoom + ((_camTargetZoom - _camStartZoom) * eased);
            (_centerLat, _centerLon) = TelemetryTrajectoryBuilder.NormalizedMercatorToLatLon(nx, ny);
            cameraMoved = true;

            if (rawT >= 1.0)
            {
                _isCameraAnimating = false;
                _zoom = _camTargetZoom;
                (_centerLat, _centerLon) = TelemetryTrajectoryBuilder.NormalizedMercatorToLatLon(_camTargetNx, _camTargetNy);
                RebuildClustersAndMarkers(forceRebuild: false);
            }
            else if (Math.Abs(_zoom - _lastClusterZoom) >= 0.45)
            {
                RebuildClustersAndMarkers(forceRebuild: false);
            }
        }

        // 2. Smooth trajectory fade-out on hover exit
        if (_isTrajectoryFadingOut)
        {
            double fadeT = Math.Clamp((now - _fadeOutStartTick) / 180.0, 0.0, 1.0);
            TrajectoryCanvas.Opacity = 1.0 - fadeT;
            if (fadeT >= 1.0)
            {
                ClearTrajectoryVisualsImmediate();
            }
        }

        // 3. Advance hero & secondary path progress
        bool anySecondaryAnimating = false;
        if (!_isTrajectoryFadingOut)
        {
            if (_isHeroAnimating && _heroTrajectory.HasValidCoordinates)
            {
                double rawP = Math.Clamp((now - _heroAnimStartTick) / Math.Max(1.0, _heroAnimDurationMs), 0.0, 1.0);
                _heroLastProgress = rawP;
                if (rawP >= 1.0)
                {
                    _isHeroAnimating = false;
                }
            }

            foreach (var sec in _secondaryPaths)
            {
                if (!sec.IsComplete)
                {
                    if (now - sec.StartTick >= sec.DurationMs)
                    {
                        sec.IsComplete = true;
                    }
                    else
                    {
                        anySecondaryAnimating = true;
                    }
                }
            }
        }

        if (cameraMoved)
        {
            RefreshMapVisuals(updateTiles: true);
        }
        else
        {
            RenderCurrentTrajectories(vw, vh, now);
        }

        bool needsNextFrame = _isCameraAnimating ||
                              _isTrajectoryFadingOut ||
                              _isHeroAnimating ||
                              anySecondaryAnimating ||
                              _isPulseActive;

        if (!needsNextFrame)
        {
            StopRenderLoop();
        }
    }

    private void RenderCurrentTrajectories(double vw, double vh, long? nowOverride = null)
    {
        long now = nowOverride ?? Environment.TickCount64;

        // Takeoff radar pulse ring
        if (_isPulseActive && !_isTrajectoryFadingOut)
        {
            var (pulseX, pulseY) = TelemetryTrajectoryBuilder.ProjectToViewport(
                _pulseLat, _pulseLon, _centerLat, _centerLon, _zoom, vw, vh);

            double cycle = ((now - _pulseStartTick) % 1500L) / 1500.0;
            double easeCycle = 1.0 - Math.Pow(1.0 - cycle, 2.2);
            double scale = 0.36 + (easeCycle * 1.08);
            double alpha = Math.Clamp((1.0 - cycle) * 0.85, 0.0, 0.85);

            TakeoffPulseRing.Visibility = Visibility.Visible;
            TakeoffPulseScale.ScaleX = scale;
            TakeoffPulseScale.ScaleY = scale;
            TakeoffPulseRing.Opacity = alpha;
            Canvas.SetLeft(TakeoffPulseRing, pulseX - 28.0);
            Canvas.SetTop(TakeoffPulseRing, pulseY - 28.0);
        }
        else if (!_isTrajectoryFadingOut)
        {
            TakeoffPulseRing.Visibility = Visibility.Collapsed;
        }

        // Secondary cluster paths
        foreach (var sec in _secondaryPaths)
        {
            double rawP = Math.Clamp((now - sec.StartTick) / Math.Max(1.0, sec.DurationMs), 0.0, 1.0);
            if (rawP <= 0.001)
            {
                sec.CasingLine.Points.Clear();
                sec.ActiveLine.Points.Clear();
                continue;
            }

            var sample = FlightMapEngine.SampleAnimatedTrajectory(sec.Trajectory, rawP);
            if (sample is null) continue;

            var pts = ProjectPointsToPolyline(sample.RevealedPoints, vw, vh);
            sec.CasingLine.Points = ClonePointCollection(pts);
            sec.ActiveLine.Points = pts;
        }

        // Hero animated flight trajectory
        if (!_heroTrajectory.HasValidCoordinates)
        {
            return;
        }

        double heroRawP = _isHeroAnimating
            ? Math.Clamp((now - _heroAnimStartTick) / Math.Max(1.0, _heroAnimDurationMs), 0.0, 1.0)
            : _heroLastProgress;

        // Ghost full route guide fades in smoothly over first 230ms
        double ghostFade = Math.Clamp((now - _heroAnimStartTick) / 230.0, 0.0, 1.0);
        HeroGhostCasingPolyline.Opacity = ghostFade * 0.45;
        HeroGhostPolyline.Opacity = ghostFade * 0.50;

        var ghostPts = ProjectTrajectoryFull(_heroTrajectory.Points, vw, vh);
        HeroGhostCasingPolyline.Points = ClonePointCollection(ghostPts);
        HeroGhostPolyline.Points = ghostPts;

        var heroSample = FlightMapEngine.SampleAnimatedTrajectory(_heroTrajectory, heroRawP);
        if (heroSample is null) return;

        var activePts = ProjectPointsToPolyline(heroSample.RevealedPoints, vw, vh);
        HeroGlowPolyline.Points = ClonePointCollection(activePts);
        HeroCasingPolyline.Points = ClonePointCollection(activePts);
        HeroActivePolyline.Points = activePts;

        // Gliding directional drone chevron at exact leading tip
        var (tipX, tipY) = TelemetryTrajectoryBuilder.ProjectToViewport(
            heroSample.TipLatitude,
            heroSample.TipLongitude,
            _centerLat,
            _centerLon,
            _zoom,
            vw,
            vh);
        Canvas.SetLeft(AnimatedDroneMarker, tipX - 17.0);
        Canvas.SetTop(AnimatedDroneMarker, tipY - 17.0);
        AnimatedDroneHeadingRotate.Angle = heroSample.TipHeadingDegrees;
        AnimatedDroneMarker.Visibility = Visibility.Visible;

        // Landing end dot pops in smoothly as trajectory arrives
        if (_heroTrajectory.SpanMeters >= 3.0 && heroRawP >= 0.82)
        {
            var end = _heroTrajectory.Points[^1];
            var (endX, endY) = TelemetryTrajectoryBuilder.ProjectToViewport(
                end.Latitude, end.Longitude, _centerLat, _centerLon, _zoom, vw, vh);
            Canvas.SetLeft(LandingEndDot, endX - 5.0);
            Canvas.SetTop(LandingEndDot, endY - 5.0);
            LandingEndDot.Opacity = Math.Clamp((heroRawP - 0.82) / 0.18, 0.0, 1.0);
            LandingEndDot.Visibility = Visibility.Visible;
        }
        else
        {
            LandingEndDot.Visibility = Visibility.Collapsed;
        }
    }

    private PointCollection ProjectTrajectoryFull(IReadOnlyList<DroneTrajectoryPoint> points, double vw, double vh)
    {
        var collection = new PointCollection();
        double lastX = double.NaN;
        double lastY = double.NaN;

        for (int i = 0; i < points.Count; i++)
        {
            var (px, py) = TelemetryTrajectoryBuilder.ProjectToViewport(
                points[i].Latitude, points[i].Longitude, _centerLat, _centerLon, _zoom, vw, vh);

            bool isEndpoint = (i == 0) || (i == points.Count - 1);
            if (!isEndpoint && !double.IsNaN(lastX))
            {
                double dx = px - lastX;
                double dy = py - lastY;
                if ((dx * dx) + (dy * dy) < 2.25) continue;
            }

            collection.Add(new Point(px, py));
            lastX = px;
            lastY = py;
        }

        return collection;
    }

    private PointCollection ProjectPointsToPolyline(IReadOnlyList<AnimatedTrajectoryPoint> points, double vw, double vh)
    {
        var collection = new PointCollection();
        double lastX = double.NaN;
        double lastY = double.NaN;

        for (int i = 0; i < points.Count; i++)
        {
            var (px, py) = TelemetryTrajectoryBuilder.ProjectToViewport(
                points[i].Latitude, points[i].Longitude, _centerLat, _centerLon, _zoom, vw, vh);

            bool isEndpoint = (i == 0) || (i == points.Count - 1);
            if (!isEndpoint && !double.IsNaN(lastX))
            {
                double dx = px - lastX;
                double dy = py - lastY;
                if ((dx * dx) + (dy * dy) < 1.96) continue;
            }

            collection.Add(new Point(px, py));
            lastX = px;
            lastY = py;
        }

        return collection;
    }

    private static PointCollection ClonePointCollection(PointCollection source)
    {
        var clone = new PointCollection();
        for (int i = 0; i < source.Count; i++)
        {
            clone.Add(source[i]);
        }
        return clone;
    }

    // =========================================================================
    // Smooth Camera Pan, Cursor-Anchored Wheel Zoom & Fly-To
    // =========================================================================

    private void AnimateCameraTo(double targetLat, double targetLon, double targetZoom, double durationMs)
    {
        double clampedZoom = Math.Clamp(targetZoom, FlightMapEngine.FlightMapMinZoom, FlightMapEngine.FlightMapMaxZoom);
        (_camStartNx, _camStartNy) = TelemetryTrajectoryBuilder.LatLonToNormalizedMercator(_centerLat, _centerLon);
        (_camTargetNx, _camTargetNy) = TelemetryTrajectoryBuilder.LatLonToNormalizedMercator(targetLat, targetLon);

        // Shortest horizontal wrap across antimeridian
        double dNx = _camTargetNx - _camStartNx;
        if (dNx > 0.5) _camTargetNx -= 1.0;
        else if (dNx < -0.5) _camTargetNx += 1.0;

        _camStartZoom = _zoom;
        _camTargetZoom = clampedZoom;
        _camAnimDurationMs = durationMs;
        _camAnimStartTick = Environment.TickCount64;
        _isCameraAnimating = true;
        EnsureRenderLoopRunning();
    }

    private void StopCameraAnimation()
    {
        _isCameraAnimating = false;
    }

    private void SmoothZoomByDeltaAt(double zoomDelta, double anchorX, double anchorY, double durationMs = 130.0)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw <= 4 || vh <= 4) return;

        double baseZoom = _isCameraAnimating ? _camTargetZoom : _zoom;
        double baseLat = _centerLat;
        double baseLon = _centerLon;
        if (_isCameraAnimating)
        {
            (baseLat, baseLon) = TelemetryTrajectoryBuilder.NormalizedMercatorToLatLon(_camTargetNx, _camTargetNy);
        }

        double newZoom = Math.Clamp(baseZoom + zoomDelta, FlightMapEngine.FlightMapMinZoom, FlightMapEngine.FlightMapMaxZoom);
        if (Math.Abs(newZoom - baseZoom) < 0.001) return;

        var (newCenterLat, newCenterLon) = TelemetryTrajectoryBuilder.ComputeCursorAnchoredCenter(
            baseLat,
            baseLon,
            baseZoom,
            newZoom,
            anchorX,
            anchorY,
            vw,
            vh);

        AnimateCameraTo(newCenterLat, newCenterLon, newZoom, durationMs);
    }

    private void OnViewportPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        // Let ScrollViewers inside Preview Card or Flight List Drawer scroll naturally
        if (IsDescendantOf(e.OriginalSource as DependencyObject, FlightPreviewCard) ||
            IsDescendantOf(e.OriginalSource as DependencyObject, FlightListDrawer))
        {
            return;
        }

        var pt = e.GetCurrentPoint(MapViewportGrid);
        int delta = pt.Properties.MouseWheelDelta;
        if (delta == 0) return;

        e.Handled = true;
        double zoomDelta = (delta / 120.0) * 0.65;
        SmoothZoomByDeltaAt(zoomDelta, pt.Position.X, pt.Position.Y, durationMs: 125.0);
    }

    private void OnSurfacePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(MapViewportGrid);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
        {
            return;
        }

        e.Handled = true;
        StopCameraAnimation();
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

        var pos = e.GetCurrentPoint(MapViewportGrid).Position;
        double dx = pos.X - _pointerDownPoint.X;
        double dy = pos.Y - _pointerDownPoint.Y;

        if (!_wasDragged && ((dx * dx) + (dy * dy)) >= (DragThresholdPixels * DragThresholdPixels))
        {
            _wasDragged = true;
            UpdateCursorSafe(InputSystemCursorShape.SizeAll);
        }

        if (_wasDragged)
        {
            e.Handled = true;
            double worldPixels = 256.0 * Math.Pow(2.0, _zoom);
            double newNx = _panStartCenterNx - (dx / worldPixels);
            double newNy = _panStartCenterNy - (dy / worldPixels);
            (_centerLat, _centerLon) = TelemetryTrajectoryBuilder.NormalizedMercatorToLatLon(newNx, newNy);
            RefreshMapVisuals(updateTiles: true);
        }
    }

    private void OnSurfacePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPointerPressed || e.Pointer.PointerId != _activePointerId) return;

        e.Handled = true;
        bool dragged = _wasDragged;
        ReleasePointerState(e.Pointer);

        if (!dragged && _activeNode is not null)
        {
            ClearActivePreview(animateFadeOut: true);
        }
    }

    private void OnSurfacePointerCanceled(object sender, PointerRoutedEventArgs e) => ReleasePointerState(e.Pointer);
    private void OnSurfacePointerCaptureLost(object sender, PointerRoutedEventArgs e) => ReleasePointerState(null);

    private void OnSurfaceDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var pos = e.GetPosition(MapViewportGrid);
        SmoothZoomByDeltaAt(+1.4, pos.X, pos.Y, durationMs: 260.0);
    }

    private void ReleasePointerState(Pointer? pointer)
    {
        _isPointerPressed = false;
        _wasDragged = false;
        if (pointer is not null)
        {
            try { MapInteractionSurface.ReleasePointerCapture(pointer); } catch { }
        }
        UpdateCursorSafe(InputSystemCursorShape.Arrow);
    }

    // =========================================================================
    // Toolbar, Card & Drawer Event Handlers
    // =========================================================================

    private void OnSourceFilterChecked(object sender, RoutedEventArgs e)
    {
        if (!_isPageConstructed || sender is not RadioButton rb || rb.Tag is not string tag) return;

        _sourceFilter = tag switch
        {
            "Cloud" => FlightMapSourceFilter.Cloud,
            "MemoryCard" => FlightMapSourceFilter.MemoryCard,
            _ => FlightMapSourceFilter.All
        };

        ClearActivePreview(animateFadeOut: false);
        ReloadMappedCatalogAndRefresh(autoFitIfFirstTime: false);
        if (_filteredMappedItems.Count > 0)
        {
            FitAllMappedFlights(animate: true);
        }
    }

    private void OnResetMapFiltersClicked(object sender, RoutedEventArgs e)
    {
        ViewModel.SearchQuery = string.Empty;
        _sourceFilter = FlightMapSourceFilter.All;
        SourceFilterAllBtn.IsChecked = true;
        ReloadMappedCatalogAndRefresh(autoFitIfFirstTime: false);
        if (_filteredMappedItems.Count > 0)
        {
            FitAllMappedFlights(animate: true);
        }
    }

    private void OnGoToAccountsClicked(object sender, RoutedEventArgs e) =>
        App.MainAppWindow?.NavigateByTag("accounts");

    private void OnLayerToggleClicked(object sender, RoutedEventArgs e)
    {
        _mapStyle = _mapStyle == TelemetryMapStyle.Satellite
            ? TelemetryMapStyle.Street
            : TelemetryMapStyle.Satellite;

        UpdateLayerLabel();
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw > 4 && vh > 4)
        {
            UpdateSlippyTiles(vw, vh);
        }
    }

    private void UpdateLayerLabel()
    {
        LayerModeText.Text = _mapStyle == TelemetryMapStyle.Satellite
            ? ViewModel.Loc.FlightMapLayerSatellite
            : ViewModel.Loc.FlightMapLayerStreet;
    }

    private void OnFitAllFlightsClicked(object sender, RoutedEventArgs e)
    {
        if (_filteredMappedItems.Count == 0) return;
        FitAllMappedFlights(animate: true);
    }

    private void OnZoomInClicked(object sender, RoutedEventArgs e)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        SmoothZoomByDeltaAt(+1.0, vw * 0.5, vh * 0.5, durationMs: 180.0);
    }

    private void OnZoomOutClicked(object sender, RoutedEventArgs e)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        SmoothZoomByDeltaAt(-1.0, vw * 0.5, vh * 0.5, durationMs: 180.0);
    }

    private void OnToggleFlightListClicked(object sender, RoutedEventArgs e)
    {
        SetFlightListDrawerOpen(ToggleFlightListBtn.IsChecked == true);
    }

    private void OnCloseFlightListDrawerClicked(object sender, RoutedEventArgs e)
    {
        SetFlightListDrawerOpen(false);
    }

    private void SetFlightListDrawerOpen(bool open)
    {
        _isFlightListOpen = open;
        ToggleFlightListBtn.IsChecked = open;
        CompositionMotionHelper.SetFloatingVisibleAnimated(
            FlightListDrawer,
            shouldShow: open,
            offsetX: 22f,
            offsetY: 0f,
            hiddenScale: 0.97f,
            enterDurationMs: 220,
            exitDurationMs: 155);

        if (_activeNode is not null && FlightPreviewCard.Visibility == Visibility.Visible)
        {
            PositionPreviewCardForNode(_activeNode);
        }
    }

    private void OnClosePinnedPreviewClicked(object sender, RoutedEventArgs e)
    {
        ClearActivePreview(animateFadeOut: true);
    }

    private void OnPlaySingleFootageClicked(object sender, RoutedEventArgs e)
    {
        if (_spotlightItem is not null)
        {
            OpenFootageInViewer(_spotlightItem, _filteredMappedItems);
        }
    }

    private void OnPlaySingleFootageTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (_spotlightItem is not null)
        {
            OpenFootageInViewer(_spotlightItem, _filteredMappedItems);
        }
    }

    private void OnReplaySingleAnimationClicked(object sender, RoutedEventArgs e)
    {
        if (_spotlightItem is not null && _heroTrajectory.HasValidCoordinates)
        {
            StartHeroTrajectoryAnimation(_heroTrajectory, _spotlightItem);
        }
    }

    private void OnFocusSingleTrajectoryClicked(object sender, RoutedEventArgs e)
    {
        if (!_heroTrajectory.HasValidCoordinates) return;
        _isPreviewPinned = true;
        CloseSinglePinnedBtn.Visibility = Visibility.Visible;
        UpdateStatusHintPill();

        var (vw, vh) = GetEffectiveViewportSize();
        var fit = FlightMapEngine.ComputeTrajectoryFit(_heroTrajectory, vw, vh, paddingPx: 110.0);
        AnimateCameraTo(fit.CenterLatitude, fit.CenterLongitude, fit.Zoom, durationMs: 380.0);
    }

    private void OnZoomClusterClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNode is null || !_activeNode.CanZoomToSeparate) return;
        var (vw, vh) = GetEffectiveViewportSize();
        var coords = _activeNode.Items
            .Where(i => i.HasGpsCoordinates)
            .Select(i => (i.Latitude!.Value, i.Longitude!.Value));

        var fit = FlightMapEngine.ComputeBoundsFit(
            coords,
            vw,
            vh,
            paddingPx: 120.0,
            defaultSinglePointZoom: Math.Min(FlightMapEngine.FlightMapMaxZoom, _zoom + 2.2),
            minZoom: Math.Min(FlightMapEngine.FlightMapMaxZoom, _zoom + 1.6),
            maxZoom: 18.4);

        ClearActivePreview(animateFadeOut: true);
        AnimateCameraTo(fit.CenterLatitude, fit.CenterLongitude, fit.Zoom, durationMs: 360.0);
    }

    // Drawer item interactions
    private void OnDrawerItemPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Border { Tag: UnifiedFootageItem item }) return;
        CompositionMotionHelper.AnimateCardScale(sender as UIElement ?? MapViewportGrid, 1.015f);

        if (_isPreviewPinned) return;
        var node = _visibleNodes.FirstOrDefault(n =>
            n.Items.Any(i => string.Equals(i.UniqueKey, item.UniqueKey, StringComparison.Ordinal)));
        if (node is not null)
        {
            ActivateNodePreview(node, pinned: false, preferredSpotlight: item);
        }
    }

    private void OnDrawerItemPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement el)
        {
            CompositionMotionHelper.AnimateCardScale(el, 1.0f);
        }

        if (!_isPreviewPinned && !_isPointerInsideCard && _hoveredMarkerKey is null)
        {
            _hoverLeaveTimer.Stop();
            _hoverLeaveTimer.Start();
        }
    }

    private void OnDrawerItemTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not Border { Tag: UnifiedFootageItem item } || !item.HasGpsCoordinates) return;
        e.Handled = true;

        double targetZoom = Math.Max(_zoom, 16.0);
        var cached = ViewModel.TryGetCachedFlightTrajectory(item);
        if (cached is { HasValidCoordinates: true, SpanMeters: >= 4.0 })
        {
            var (vw, vh) = GetEffectiveViewportSize();
            var fit = FlightMapEngine.ComputeTrajectoryFit(cached, Math.Max(320.0, vw - 310.0), vh, paddingPx: 110.0);
            AnimateCameraTo(fit.CenterLatitude, fit.CenterLongitude, fit.Zoom, durationMs: 380.0);
        }
        else
        {
            AnimateCameraTo(item.Latitude!.Value, item.Longitude!.Value, targetZoom, durationMs: 380.0);
        }

        // Pin immediately once clusters catch up or using a synthetic single-item anchor until zoom settles
        var existingNode = _visibleNodes.FirstOrDefault(n =>
            n.Items.Any(i => string.Equals(i.UniqueKey, item.UniqueKey, StringComparison.Ordinal)));
        if (existingNode is not null)
        {
            ActivateNodePreview(existingNode, pinned: true, preferredSpotlight: item);
        }
    }

    private void OnDrawerItemDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is not Border { Tag: UnifiedFootageItem item }) return;
        e.Handled = true;
        OpenFootageInViewer(item, _filteredMappedItems);
    }

    private void OpenFootageInViewer(UnifiedFootageItem item, IReadOnlyList<UnifiedFootageItem> playlist)
    {
        App.MainAppWindow?.OpenMediaViewer(item, null, playlist);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private (double Width, double Height) GetEffectiveViewportSize()
    {
        double vw = MapViewportGrid.ActualWidth > 4 ? MapViewportGrid.ActualWidth : ActualWidth;
        double vh = MapViewportGrid.ActualHeight > 4 ? MapViewportGrid.ActualHeight : ActualHeight;
        return (vw, vh);
    }

    private static string FormatLatLonLabel(double lat, double lon) =>
        string.Create(CultureInfo.InvariantCulture, $"{lat:F5}, {lon:F5}");

    private static void SetImageSourceSafe(Image target, string? path, int decodeWidth)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            target.Source = null;
            return;
        }

        try
        {
            var bmp = new BitmapImage { DecodePixelWidth = decodeWidth };
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            target.Source = bmp;
        }
        catch
        {
            target.Source = null;
        }
    }

    private static bool IsDescendantOf(DependencyObject? child, DependencyObject ancestor)
    {
        var cur = child;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, ancestor)) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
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
