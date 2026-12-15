using System.ComponentModel;
using System.Globalization;
using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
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
    private const int MaxSimultaneousClusterPaths = 4;
    private const int MaxActiveTileVisuals = 56;
    private const long PolylineDrawThrottleMs = 32;

    private static readonly Color EmeraldColor = Color.FromArgb(255, 16, 185, 129);
    private static readonly Color CyanColor = Color.FromArgb(255, 56, 189, 248);
    private static readonly Color AmberColor = Color.FromArgb(255, 245, 158, 11);
    private static readonly Color MixedVioletColor = Color.FromArgb(255, 129, 140, 248);
    private static readonly Color DarkInkColor = Color.FromArgb(238, 9, 13, 22);

    // Pre-allocated reusable brushes to prevent per-hover/per-frame WinRT brush allocations
    private static readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);
    private static readonly SolidColorBrush WhiteBrush = new(Colors.White);
    private static readonly SolidColorBrush DarkInkBrush = new(DarkInkColor);
    private static readonly SolidColorBrush SecondaryCasingBrush = new(Color.FromArgb(125, 5, 10, 20));
    private static readonly SolidColorBrush SpotlightRowBgBrush = new(Color.FromArgb(46, 56, 189, 248));
    private static readonly SolidColorBrush SpotlightRowBorderBrush = new(Color.FromArgb(170, 56, 189, 248));
    private static readonly SolidColorBrush RowLightBgBrush = new(Color.FromArgb(220, 241, 245, 249));
    private static readonly SolidColorBrush RowDarkBgBrush = new(Color.FromArgb(72, 30, 41, 59));
    private static readonly SolidColorBrush ThumbBackdropBrush = new(Color.FromArgb(140, 8, 12, 22));
    private static readonly SolidColorBrush DurationPillBgBrush = new(Color.FromArgb(200, 9, 13, 22));
    private static readonly SolidColorBrush CyanTextBrush = new(CyanColor);

    private static readonly Dictionary<FlightNodeSourceCategory, (SolidColorBrush Core, SolidColorBrush IdleHaloFill, SolidColorBrush IdleHaloStroke, SolidColorBrush ActiveHaloFill)> MarkerBrushPalette = new()
    {
        [FlightNodeSourceCategory.SyncedBoth] = CreateMarkerBrushes(EmeraldColor),
        [FlightNodeSourceCategory.CloudOnly] = CreateMarkerBrushes(CyanColor),
        [FlightNodeSourceCategory.MemoryCardOnly] = CreateMarkerBrushes(AmberColor),
        [FlightNodeSourceCategory.Mixed] = CreateMarkerBrushes(MixedVioletColor)
    };

    private static readonly SolidColorBrush[] SecondaryPathBrushes =
    [
        new(Color.FromArgb(180, 16, 185, 129)),
        new(Color.FromArgb(175, 167, 139, 250)),
        new(Color.FromArgb(175, 245, 158, 11)),
        new(Color.FromArgb(170, 56, 189, 248))
    ];

    private static (SolidColorBrush, SolidColorBrush, SolidColorBrush, SolidColorBrush) CreateMarkerBrushes(Color c) =>
    (
        new SolidColorBrush(c),
        new SolidColorBrush(Color.FromArgb(46, c.R, c.G, c.B)),
        new SolidColorBrush(Color.FromArgb(145, c.R, c.G, c.B)),
        new SolidColorBrush(Color.FromArgb(92, c.R, c.G, c.B))
    );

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

    private sealed class MarkerVisualEntry
    {
        public required FlightMapNode Node { get; set; }
        public required Grid RootElement { get; init; }
        public required Ellipse HaloEllipse { get; init; }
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
        public long LastDrawTick { get; set; }
        public bool IsComplete { get; set; }
        public bool HasRenderedFinalFrame { get; set; }
    }

    private readonly bool _isPageConstructed;
    private readonly Dictionary<string, ActiveTileVisual> _tileVisuals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MarkerVisualEntry> _markerVisuals = new(StringComparer.Ordinal);
    private readonly List<SecondaryAnimatedPath> _secondaryPaths = [];
    private readonly List<Image> _clusterRowImages = [];
    private readonly DispatcherTimer _hoverLeaveTimer;

    private CancellationTokenSource? _tileSessionCts;
    private CancellationTokenSource? _trajectoryLoadCts;
    private bool _tileRefreshQueued;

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

    // Map pointer pan state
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
    private bool _pendingPinnedAutoFrame;
    private bool _isPointerInsideCard;
    private string? _hoveredMarkerKey;
    private string? _highlightedActiveKey;
    private string? _highlightedHoverKey;
    private readonly List<(UnifiedFootageItem Item, PropertyChangedEventHandler Handler)> _activePreviewPropSubs = [];
    private readonly Dictionary<string, Border> _clusterRowBorders = new(StringComparer.Ordinal);

    // Floating preview card smart positioning, smooth glide & manual drag state
    private bool _isCardManuallyPositioned;
    private int _manualDockIndex = -1;
    private bool _isCardGliding;
    private long _cardGlideStartTick;
    private double _cardGlideFromLeft;
    private double _cardGlideFromTop;
    private double _cardGlideToLeft;
    private double _cardGlideToTop;
    private bool _isDraggingCard;
    private bool _cardDragMoved;
    private uint _cardDragPointerId;
    private Point _cardDragDownViewportPt;
    private double _cardDragStartLeft;
    private double _cardDragStartTop;

    // Trajectory animation state (strictly finite — 0 idle CPU / 0 idle RAM)
    private DroneTrajectorySummary _heroTrajectory = DroneTrajectorySummary.Empty;
    private bool _isHeroAnimating;
    private bool _heroGhostDirty;
    private bool _heroActiveDirty;
    private long _heroAnimStartTick;
    private long _heroLastPolylineDrawTick;
    private double _heroAnimDurationMs = 1100.0;
    private double _heroLastProgress;
    private bool _isPulseShown;
    private double _pulseLat;
    private double _pulseLon;
    private bool _isTrajectoryFadingOut;
    private long _fadeOutStartTick;
    private bool _isRenderLoopHooked;

    // Flight List drawer state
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
        StopGpuTakeoffPulse();
        CancelTrajectoryLoads();
        UnsubscribeActivePreviewProperties();
        ClearClusterRowVisuals();
        ClearImageSource(SingleThumbnailImage);
        ResetTileSession();
    }

    private void OnPageActualThemeChanged(FrameworkElement sender, object args)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw > 4 && vh > 4)
        {
            DrawTacticalGrid(vw, vh);
        }

        if (_activeNode is { IsCluster: true })
        {
            string? spotKey = _spotlightItem?.UniqueKey;
            foreach (var kv in _clusterRowBorders)
            {
                ApplyClusterRowVisualState(kv.Value, string.Equals(kv.Key, spotKey, StringComparison.Ordinal));
            }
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
            RefreshMapVisuals(fetchNewTiles: true);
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
        if (!_isCardManuallyPositioned)
        {
            PositionPreviewCardForNode(_activeNode, animateGlide: false);
        }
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
            AnimateCameraTo(target.CenterLatitude, target.CenterLongitude, target.Zoom, durationMs: 360.0);
        }
        else
        {
            StopCameraAnimation();
            _centerLat = target.CenterLatitude;
            _centerLon = target.CenterLongitude;
            _zoom = target.Zoom;
            RebuildClustersAndMarkers(forceRebuild: true);
            RefreshMapVisuals(fetchNewTiles: true);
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
    // Viewport Sizing, Tactical Grid & Bounded Slippy Tile Engine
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
        RefreshMapVisuals(fetchNewTiles: true);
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

    private void RefreshMapVisuals(bool fetchNewTiles)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw <= 4 || vh <= 4) return;

        RepositionMarkerVisuals(vw, vh);
        MarkAllTrajectoriesDirty();
        RenderCurrentTrajectories(vw, vh, forceCameraRedraw: true);

        if (_activeNode is not null && FlightPreviewCard.Visibility == Visibility.Visible)
        {
            if (_isCardManuallyPositioned)
            {
                ClampPreviewCardInsideViewport();
            }
            else if (!_isCameraAnimating)
            {
                PositionPreviewCardForNode(_activeNode, animateGlide: !_isPointerPressed);
            }
        }

        var (barW, barLabel) = TelemetryTrajectoryBuilder.ComputeNiceScaleBar(_centerLat, _zoom, maxBarWidthPx: 72.0);
        ScaleBarLine.Width = barW;
        ScaleBarText.Text = barLabel;

        UpdateSlippyTiles(vw, vh, fetchMissingTiles: fetchNewTiles);
    }

    private void UpdateSlippyTiles(double vw, double vh, bool fetchMissingTiles)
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
                    allTargetTilesReady = false;
                    if (!fetchMissingTiles)
                    {
                        continue;
                    }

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

        // Reposition visible tiles and strictly prune off-screen & stale fallback tiles across ALL zoom levels
        long nowTick = Environment.TickCount64;
        var keysToRemove = new List<string>();
        var retainedNonTarget = new List<(string Key, double DistSq)>();

        foreach (var kv in _tileVisuals)
        {
            var entry = kv.Value;
            if (entry.Style != _mapStyle)
            {
                keysToRemove.Add(kv.Key);
                continue;
            }

            bool isTargetZoom = entry.Z == targetZ;

            // Keep failed target tiles as zero-visual tombstones while on-screen during cooldown to guarantee zero re-fetch loops
            if (entry.IsFailed)
            {
                if (!isTargetZoom || !neededTargetKeys.Contains(kv.Key) || (nowTick - entry.FailedAtTick) >= 20_000)
                {
                    keysToRemove.Add(kv.Key);
                }
                continue;
            }

            int zoomDiff = Math.Abs(entry.Z - targetZ);

            // Never keep un-loaded fallback tiles or fallback tiles >1 zoom level away (prevents huge stretched GPU surfaces)
            if (!isTargetZoom && (allTargetTilesReady || !entry.IsLoaded || zoomDiff > 1))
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

            // Prune ANY off-screen tile (target OR fallback) so Canvas & WIC/D2D surfaces stay strictly bounded
            double pad = isTargetZoom ? tileSizePx * 0.35 : 8.0;
            bool isOffscreen = (px + tileSizePx < -pad) || (px > vw + pad) ||
                               (py + tileSizePx < -pad) || (py > vh + pad);

            if (isOffscreen && (!isTargetZoom || !neededTargetKeys.Contains(kv.Key)))
            {
                keysToRemove.Add(kv.Key);
                continue;
            }

            if (entry.ImageElement is { } imgEl)
            {
                imgEl.Width = tileSizePx + 0.8;
                imgEl.Height = tileSizePx + 0.8;
                Canvas.SetLeft(imgEl, px);
                Canvas.SetTop(imgEl, py);
                Canvas.SetZIndex(imgEl, isTargetZoom ? 2 : 1);
            }

            if (!isTargetZoom)
            {
                double cx = px + (tileSizePx * 0.5) - (vw * 0.5);
                double cy = py + (tileSizePx * 0.5) - (vh * 0.5);
                retainedNonTarget.Add((kv.Key, (cx * cx) + (cy * cy)));
            }
        }

        foreach (var remKey in keysToRemove)
        {
            RemoveTileVisual(remKey);
        }

        // Hard cap total active Image controls in TileCanvas to prevent GPU texture growth under any zoom/pan pattern
        if (_tileVisuals.Count > MaxActiveTileVisuals && retainedNonTarget.Count > 0)
        {
            int excess = _tileVisuals.Count - MaxActiveTileVisuals;
            foreach (var extra in retainedNonTarget.OrderByDescending(x => x.DistSq).Take(excess))
            {
                RemoveTileVisual(extra.Key);
            }
        }
    }

    private void RemoveTileVisual(string key)
    {
        if (_tileVisuals.Remove(key, out var removed))
        {
            ReleaseTileImageElement(removed);
        }
    }

    private void ReleaseTileImageElement(ActiveTileVisual entry)
    {
        if (entry.ImageElement is { } img)
        {
            img.Source = null;
            TileCanvas.Children.Remove(img);
            entry.ImageElement = null;
        }
    }

    private void QueueTileCleanupRefresh()
    {
        if (_tileRefreshQueued) return;
        _tileRefreshQueued = true;

        DispatcherQueue.TryEnqueue(() =>
        {
            _tileRefreshQueued = false;
            var (vw, vh) = GetEffectiveViewportSize();
            if (vw > 4 && vh > 4)
            {
                // Completion/failure callbacks ONLY prune stale fallback tiles; never spawn new fetches!
                UpdateSlippyTiles(vw, vh, fetchMissingTiles: false);
            }
        });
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
                    ReleaseTileImageElement(entry);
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
                    QueueTileCleanupRefresh();
                }
                else
                {
                    entry.IsFailed = true;
                    entry.FailedAtTick = Environment.TickCount64;
                    ReleaseTileImageElement(entry);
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

    private void ResetTileSession()
    {
        var prev = Interlocked.Exchange(ref _tileSessionCts, new CancellationTokenSource());
        prev?.Cancel();
        prev?.Dispose();
        _tileRefreshQueued = false;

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

    // =========================================================================
    // First-Point Markers & Adaptive Screen-Space Clustering
    // =========================================================================

    private void RebuildClustersAndMarkers(bool forceRebuild)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw <= 4 || vh <= 4) return;

        if (!forceRebuild && !double.IsNaN(_lastClusterZoom) && Math.Abs(_zoom - _lastClusterZoom) < 0.28)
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

        // Remove stale markers and cleanly unhook event handlers
        var toRemove = _markerVisuals.Keys.Where(k => !nextKeys.Contains(k)).ToList();
        foreach (var k in toRemove)
        {
            if (_markerVisuals.Remove(k, out var removed))
            {
                removed.RootElement.PointerEntered -= OnMarkerPointerEntered;
                removed.RootElement.PointerExited -= OnMarkerPointerExited;
                removed.RootElement.Tapped -= OnMarkerTapped;
                removed.RootElement.DoubleTapped -= OnMarkerDoubleTapped;
                MarkerCanvas.Children.Remove(removed.RootElement);
            }
        }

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

        // Reconcile active node cleanly if zoom split or merged its cluster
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
                    if (!_isCardManuallyPositioned)
                    {
                        PositionPreviewCardForNode(_activeNode, animateGlide: false);
                    }
                }
            }
        }

        RepositionMarkerVisuals(vw, vh);
        _highlightedActiveKey = null;
        _highlightedHoverKey = null;
        UpdateMarkerSelectionHighlights();
        UpdateStatsAndEmptyState();
    }

    private MarkerVisualEntry CreateMarkerVisual(FlightMapNode node)
    {
        var brushes = MarkerBrushPalette[node.SourceCategory];
        bool isCluster = node.IsCluster;
        double hitSize = isCluster ? 42.0 : 30.0;

        var root = new Grid
        {
            Width = hitSize,
            Height = hitSize,
            Background = TransparentBrush,
            Tag = node
        };

        var halo = new Ellipse
        {
            Width = isCluster ? 38.0 : 24.0,
            Height = isCluster ? 38.0 : 24.0,
            Fill = brushes.IdleHaloFill,
            Stroke = brushes.IdleHaloStroke,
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
                Background = DarkInkBrush,
                BorderBrush = brushes.Core,
                BorderThickness = new Thickness(2.2),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = countText,
                    FontSize = 11,
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    Foreground = WhiteBrush,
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
                Background = brushes.Core,
                BorderBrush = WhiteBrush,
                BorderThickness = new Thickness(2.2),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Child = node.HasAnyTrajectory
                    ? new Ellipse
                    {
                        Width = 4.5,
                        Height = 4.5,
                        Fill = DarkInkBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                    : null
            };
        }

        root.Children.Add(halo);
        root.Children.Add(coreBadge);
        Canvas.SetZIndex(root, isCluster ? 14 : 10);

        root.PointerEntered += OnMarkerPointerEntered;
        root.PointerExited += OnMarkerPointerExited;
        root.Tapped += OnMarkerTapped;
        root.DoubleTapped += OnMarkerDoubleTapped;

        return new MarkerVisualEntry
        {
            Node = node,
            RootElement = root,
            HaloEllipse = halo,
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

    /// <summary>
    /// Updates only the markers whose active/hover highlight actually changed (O(1) instead of animating every marker).
    /// </summary>
    private void UpdateMarkerSelectionHighlights()
    {
        string? newActiveKey = _activeNode?.NodeKey;
        string? newHoverKey = _hoveredMarkerKey;

        string? prevActive = _highlightedActiveKey;
        string? prevHover = _highlightedHoverKey;

        _highlightedActiveKey = newActiveKey;
        _highlightedHoverKey = newHoverKey;

        ApplySingleMarkerHighlight(prevActive);
        if (prevHover != prevActive) ApplySingleMarkerHighlight(prevHover);
        if (newActiveKey != prevActive && newActiveKey != prevHover) ApplySingleMarkerHighlight(newActiveKey);
        if (newHoverKey != prevActive && newHoverKey != prevHover && newHoverKey != newActiveKey) ApplySingleMarkerHighlight(newHoverKey);
    }

    private void ApplySingleMarkerHighlight(string? key)
    {
        if (string.IsNullOrEmpty(key) || !_markerVisuals.TryGetValue(key, out var entry)) return;

        bool isActive = string.Equals(key, _highlightedActiveKey, StringComparison.Ordinal);
        bool isHovered = string.Equals(key, _highlightedHoverKey, StringComparison.Ordinal);
        var brushes = MarkerBrushPalette[entry.Node.SourceCategory];

        Canvas.SetZIndex(entry.RootElement, isActive ? 30 : (isHovered ? 22 : (entry.Node.IsCluster ? 14 : 10)));

        if (isActive || isHovered)
        {
            entry.HaloEllipse.Fill = brushes.ActiveHaloFill;
            entry.HaloEllipse.Stroke = WhiteBrush;
            entry.HaloEllipse.StrokeThickness = 1.6;
            CompositionMotionHelper.AnimateCardScale(entry.RootElement, isActive ? 1.28f : 1.18f);
        }
        else
        {
            entry.HaloEllipse.Fill = brushes.IdleHaloFill;
            entry.HaloEllipse.Stroke = brushes.IdleHaloStroke;
            entry.HaloEllipse.StrokeThickness = 1.2;
            CompositionMotionHelper.AnimateCardScale(entry.RootElement, 1.0f);
        }
    }

    // =========================================================================
    // Marker Hover, Click-to-Pin with Trajectory Clearance, & Card Dragging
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

        if (!_isPointerPressed && !_isDraggingCard)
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

        // Clicking a flight point pins it and adapts card/camera placement so the trajectory is never covered!
        bool isSameNodeAlreadyLoaded = _activeNode?.NodeKey == node.NodeKey && _heroTrajectory.HasValidCoordinates;
        _isCardManuallyPositioned = false;
        _manualDockIndex = -1;
        _pendingPinnedAutoFrame = true;

        if (isSameNodeAlreadyLoaded)
        {
            _isPreviewPinned = true;
            UpdatePinnedCardButtonsVisibility();
            UpdateStatusHintPill();
            AdjustCardAndCameraForPinnedTrajectory();
        }
        else
        {
            ActivateNodePreview(node, pinned: true);
        }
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
        if (_activeNode is null || FlightPreviewCard.Visibility != Visibility.Visible) return;

        if (_isCardManuallyPositioned)
        {
            ClampPreviewCardInsideViewport();
        }
        else
        {
            PositionPreviewCardForNode(_activeNode, animateGlide: false);
        }
    }

    private void OnInteractiveHandPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        UpdateCursorSafe(InputSystemCursorShape.Hand);
    }

    private void OnInteractiveHandPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPointerPressed && !_isDraggingCard && _hoveredMarkerKey is null)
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
        if (!_isPreviewPinned && !_isDraggingCard && _hoveredMarkerKey is null)
        {
            _hoverLeaveTimer.Stop();
            _hoverLeaveTimer.Start();
        }
    }

    // Free drag-to-reposition on FlightPreviewCard
    private void OnPreviewCardPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(MapViewportGrid);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
        {
            return;
        }

        // Do not hijack button clicks or scrollbar interaction
        if (IsInsideControl<Button>(e.OriginalSource as DependencyObject) ||
            IsInsideControl<Microsoft.UI.Xaml.Controls.Primitives.ScrollBar>(e.OriginalSource as DependencyObject))
        {
            return;
        }

        _isDraggingCard = true;
        _cardDragMoved = false;
        _cardDragPointerId = e.Pointer.PointerId;
        _cardDragDownViewportPt = pt.Position;
        _cardDragStartLeft = double.IsNaN(Canvas.GetLeft(FlightPreviewCard)) ? 16.0 : Canvas.GetLeft(FlightPreviewCard);
        _cardDragStartTop = double.IsNaN(Canvas.GetTop(FlightPreviewCard)) ? 72.0 : Canvas.GetTop(FlightPreviewCard);
    }

    private void OnPreviewCardPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingCard || e.Pointer.PointerId != _cardDragPointerId) return;

        var pos = e.GetCurrentPoint(MapViewportGrid).Position;
        double dx = pos.X - _cardDragDownViewportPt.X;
        double dy = pos.Y - _cardDragDownViewportPt.Y;

        if (!_cardDragMoved && ((dx * dx) + (dy * dy)) >= 25.0)
        {
            _cardDragMoved = true;
            _isCardGliding = false;
            _isCardManuallyPositioned = true;
            _isPreviewPinned = true;
            UpdatePinnedCardButtonsVisibility();
            UpdateStatusHintPill();
            FlightPreviewCard.CapturePointer(e.Pointer);
            UpdateCursorSafe(InputSystemCursorShape.SizeAll);
        }

        if (_cardDragMoved)
        {
            e.Handled = true;
            var (vw, vh) = GetEffectiveViewportSize();
            var (cardW, cardH) = GetCardSizeEstimate(_activeNode);
            double rightLimit = _isFlightListOpen ? 326.0 : 16.0;
            double maxLeft = Math.Max(16.0, vw - rightLimit - cardW);
            double maxTop = Math.Max(72.0, vh - 60.0 - cardH);

            double nextLeft = Math.Clamp(_cardDragStartLeft + dx, 16.0, maxLeft);
            double nextTop = Math.Clamp(_cardDragStartTop + dy, 72.0, maxTop);
            Canvas.SetLeft(FlightPreviewCard, nextLeft);
            Canvas.SetTop(FlightPreviewCard, nextTop);
        }
    }

    private void OnPreviewCardPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingCard || e.Pointer.PointerId != _cardDragPointerId) return;
        bool dragged = _cardDragMoved;
        EndCardDrag(e.Pointer);
        if (dragged)
        {
            e.Handled = true;
        }
    }

    private void OnPreviewCardPointerCanceled(object sender, PointerRoutedEventArgs e) => EndCardDrag(e.Pointer);
    private void OnPreviewCardPointerCaptureLost(object sender, PointerRoutedEventArgs e) => EndCardDrag(null);

    private void EndCardDrag(Pointer? pointer)
    {
        _isDraggingCard = false;
        _cardDragMoved = false;
        if (pointer is not null)
        {
            try { FlightPreviewCard.ReleasePointerCapture(pointer); } catch { }
        }
        UpdateCursorSafe(InputSystemCursorShape.Arrow);
    }

    private void OnCyclePreviewCardPositionClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNode is null || FlightPreviewCard.Visibility != Visibility.Visible) return;

        var (vw, vh) = GetEffectiveViewportSize();
        var (cardW, cardH) = GetCardSizeEstimate(_activeNode);
        double rightSafe = _isFlightListOpen ? 326.0 : 16.0;
        double minLeft = 16.0;
        double maxLeft = Math.Max(minLeft, vw - rightSafe - cardW);
        double minTop = 72.0;
        double maxTop = Math.Max(minTop, vh - 60.0 - cardH);

        var corners = new (double Left, double Top)[]
        {
            (minLeft, minTop),   // Top-Left
            (maxLeft, minTop),   // Top-Right
            (minLeft, maxTop),   // Bottom-Left
            (maxLeft, maxTop)    // Bottom-Right
        };

        double curLeft = double.IsNaN(Canvas.GetLeft(FlightPreviewCard)) ? minLeft : Canvas.GetLeft(FlightPreviewCard);
        double curTop = double.IsNaN(Canvas.GetTop(FlightPreviewCard)) ? minTop : Canvas.GetTop(FlightPreviewCard);

        // Pick next corner that actually moves the card away from its current spot
        int startIdx = _manualDockIndex < 0 ? 0 : (_manualDockIndex + 1) % corners.Length;
        int chosenIdx = startIdx;
        for (int step = 0; step < corners.Length; step++)
        {
            int idx = (startIdx + step) % corners.Length;
            double dist = Math.Abs(corners[idx].Left - curLeft) + Math.Abs(corners[idx].Top - curTop);
            if (dist > 45.0)
            {
                chosenIdx = idx;
                break;
            }
        }

        _manualDockIndex = chosenIdx;
        _isCardManuallyPositioned = true;
        _isPreviewPinned = true;
        UpdatePinnedCardButtonsVisibility();
        UpdateStatusHintPill();
        GlidePreviewCardTo(corners[chosenIdx].Left, corners[chosenIdx].Top, animate: true);
    }

    private void OnHoverLeaveTimerTick(object? sender, object e)
    {
        _hoverLeaveTimer.Stop();
        if (!_isPreviewPinned && !_isPointerInsideCard && !_isDraggingCard && _hoveredMarkerKey is null)
        {
            ClearActivePreview(animateFadeOut: true);
        }
    }

    private void ActivateNodePreview(FlightMapNode node, bool pinned, UnifiedFootageItem? preferredSpotlight = null)
    {
        _hoverLeaveTimer.Stop();
        _isTrajectoryFadingOut = false;
        TrajectoryCanvas.Opacity = 1.0;

        bool wasVisible = FlightPreviewCard.Visibility == Visibility.Visible;
        _activeNode = node;
        _isPreviewPinned = pinned;
        _isCardManuallyPositioned = false;
        _manualDockIndex = -1;
        _spotlightItem = preferredSpotlight ?? node.PrimaryItem;

        // Start pure-GPU radar pulse at takeoff point (0 CPU/RAM cost)
        _pulseLat = _spotlightItem.Latitude ?? node.AnchorLatitude;
        _pulseLon = _spotlightItem.Longitude ?? node.AnchorLongitude;
        StartGpuTakeoffPulse();

        PopulatePreviewCard(node, _spotlightItem);
        PositionPreviewCardForNode(node, animateGlide: wasVisible);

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

        _ = LoadAndAnimateTrajectoriesForNodeAsync(node, _spotlightItem);
    }

    private void ClearActivePreview(bool animateFadeOut)
    {
        _hoverLeaveTimer.Stop();
        CancelTrajectoryLoads();
        UnsubscribeActivePreviewProperties();
        StopGpuTakeoffPulse();

        _activeNode = null;
        _spotlightItem = null;
        _isPreviewPinned = false;
        _pendingPinnedAutoFrame = false;
        _isPointerInsideCard = false;
        _isCardManuallyPositioned = false;
        _manualDockIndex = -1;
        _isCardGliding = false;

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

        if (animateFadeOut && (_heroTrajectory.HasValidCoordinates || _secondaryPaths.Count > 0))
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

    private void UpdatePinnedCardButtonsVisibility()
    {
        var vis = _isPreviewPinned ? Visibility.Visible : Visibility.Collapsed;
        CloseSinglePinnedBtn.Visibility = vis;
        MoveSingleCardBtn.Visibility = vis;
        CloseClusterPinnedBtn.Visibility = vis;
        MoveClusterCardBtn.Visibility = vis;
    }

    private void PopulatePreviewCard(FlightMapNode node, UnifiedFootageItem? spotlight)
    {
        UnsubscribeActivePreviewProperties();
        ClearClusterRowVisuals();

        var loc = ViewModel.Loc;
        var primary = spotlight ?? node.PrimaryItem;

        if (!node.IsCluster)
        {
            SingleFootagePreviewPanel.Visibility = Visibility.Visible;
            ClusterFootagePreviewPanel.Visibility = Visibility.Collapsed;
            UpdatePinnedCardButtonsVisibility();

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
            UpdatePinnedCardButtonsVisibility();
            ZoomClusterBtn.Visibility = node.CanZoomToSeparate ? Visibility.Visible : Visibility.Collapsed;

            string locTitle = node.Items
                .Select(i => i.LocationName)
                .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
                ?? FormatLatLonLabel(node.AnchorLatitude, node.AnchorLongitude);

            ClusterLocationText.Text = locTitle;
            ClusterCountSubtitleText.Text = loc.Format("FlightMapClusterCountFormat", node.Count);

            foreach (var item in node.Items)
            {
                var row = BuildClusterFootageRow(item, isSpotlight: item.UniqueKey == primary.UniqueKey);
                _clusterRowBorders[item.UniqueKey] = row;
                ClusterItemsStack.Children.Add(row);
            }

            UpdateClusterTelemetryBanner(primary, isLoading: primary.HasSrt && ViewModel.TryGetCachedFlightTrajectory(primary) is null);
        }
    }

    private void ClearClusterRowVisuals()
    {
        foreach (var img in _clusterRowImages)
        {
            ClearImageSource(img);
        }
        _clusterRowImages.Clear();

        foreach (var row in _clusterRowBorders.Values)
        {
            row.PointerEntered -= OnClusterRowPointerEntered;
            row.Tapped -= OnClusterRowTapped;
        }
        _clusterRowBorders.Clear();
        ClusterItemsStack.Children.Clear();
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

        var thumbGrid = new Grid
        {
            Height = 44,
            CornerRadius = new CornerRadius(6),
            Background = ThumbBackdropBrush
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
        _clusterRowImages.Add(thumbImg);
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
                Background = DurationPillBgBrush,
                Child = new TextBlock
                {
                    Text = item.FormattedDuration,
                    FontSize = 9,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = WhiteBrush
                }
            });
        }

        Grid.SetColumn(thumbGrid, 0);
        rowGrid.Children.Add(thumbGrid);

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
                Foreground = CyanTextBrush,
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
        if (UiScalingService.Instance.ShouldApplyTextScale)
        {
            UiScalingService.Instance.ApplyTextScaleToSubtree(rowBorder);
        }
        return rowBorder;
    }

    private void ApplyClusterRowVisualState(Border rowBorder, bool isSpotlight)
    {
        if (isSpotlight)
        {
            rowBorder.Background = SpotlightRowBgBrush;
            rowBorder.BorderBrush = SpotlightRowBorderBrush;
        }
        else
        {
            rowBorder.Background = ActualTheme == ElementTheme.Light ? RowLightBgBrush : RowDarkBgBrush;
            rowBorder.BorderBrush = TransparentBrush;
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
        UpdateGpuTakeoffPulsePosition();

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

    // =========================================================================
    // Smart Trajectory-Avoiding Card Placement & Smooth Card Glide
    // =========================================================================

    private (double Width, double Height) GetCardSizeEstimate(FlightMapNode? node)
    {
        double cardW = FlightPreviewCard.ActualWidth > 40 ? FlightPreviewCard.ActualWidth : 334.0;
        double estH = node is { IsCluster: true }
            ? Math.Min(416.0, 128.0 + (Math.Min(node.Count, 4) * 64.0))
            : 348.0;
        double cardH = FlightPreviewCard.ActualHeight > 40 ? FlightPreviewCard.ActualHeight : estH;
        return (cardW, cardH);
    }

    private List<(double X, double Y)>? ProjectActiveTrajectoryForPlacement(double vw, double vh)
    {
        if (!_heroTrajectory.HasValidCoordinates) return null;

        var pts = _heroTrajectory.Points;
        int stride = Math.Max(1, pts.Count / 96);
        var projected = new List<(double X, double Y)>(Math.Min(pts.Count, 100));

        for (int i = 0; i < pts.Count; i += stride)
        {
            projected.Add(TelemetryTrajectoryBuilder.ProjectToViewport(
                pts[i].Latitude, pts[i].Longitude, _centerLat, _centerLon, _zoom, vw, vh));
        }

        var last = pts[^1];
        projected.Add(TelemetryTrajectoryBuilder.ProjectToViewport(
            last.Latitude, last.Longitude, _centerLat, _centerLon, _zoom, vw, vh));

        return projected;
    }

    private PopoverPlacement PositionPreviewCardForNode(FlightMapNode node, bool animateGlide)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw <= 40 || vh <= 40)
        {
            return new PopoverPlacement(16.0, 72.0, false);
        }

        double anchorLat = _spotlightItem?.Latitude ?? node.AnchorLatitude;
        double anchorLon = _spotlightItem?.Longitude ?? node.AnchorLongitude;
        var (anchorX, anchorY) = TelemetryTrajectoryBuilder.ProjectToViewport(
            anchorLat, anchorLon, _centerLat, _centerLon, _zoom, vw, vh);

        var (cardW, cardH) = GetCardSizeEstimate(node);
        double rightSafe = _isFlightListOpen ? 326.0 : 16.0;
        var trajScreenPts = ProjectActiveTrajectoryForPlacement(vw, vh);

        var placement = FlightMapEngine.ComputeTrajectoryAwarePopoverPlacement(
            anchorX,
            anchorY,
            trajScreenPts,
            cardW,
            cardH,
            vw,
            vh,
            topSafeMargin: 72.0,
            bottomSafeMargin: 60.0,
            leftSafeMargin: 16.0,
            rightSafeMargin: rightSafe,
            gapPx: node.IsCluster ? 26.0 : 22.0);

        GlidePreviewCardTo(placement.Left, placement.Top, animate: animateGlide);
        return placement;
    }

    /// <summary>
    /// When the user clicks a flight point to pin it, automatically ensures the footage card does not cover
    /// the flight path — gliding to an unobstructed side, or smoothly framing the trajectory beside the card
    /// if the path currently overlaps every slot or extends outside the viewport.
    /// </summary>
    private void AdjustCardAndCameraForPinnedTrajectory()
    {
        _pendingPinnedAutoFrame = false;
        if (_activeNode is null || _isCardManuallyPositioned) return;

        var (vw, vh) = GetEffectiveViewportSize();
        if (vw <= 100 || vh <= 100) return;

        var placement = PositionPreviewCardForNode(_activeNode, animateGlide: true);
        if (!_heroTrajectory.HasValidCoordinates || _heroTrajectory.SpanMeters < 4.0)
        {
            return;
        }

        // Check whether trajectory extends outside visible safe margins
        var trajPts = ProjectActiveTrajectoryForPlacement(vw, vh);
        bool isClipped = false;
        double sumX = 0;
        if (trajPts is { Count: > 0 })
        {
            double rightBound = _isFlightListOpen ? (vw - 322.0) : (vw - 24.0);
            foreach (var (px, py) in trajPts)
            {
                sumX += px;
                if (px < 24.0 || px > rightBound || py < 74.0 || py > vh - 64.0)
                {
                    isClipped = true;
                }
            }
        }

        if (!placement.HasTrajectoryOverlap && !isClipped)
        {
            return;
        }

        // Frame the trajectory cleanly in the open map half opposite the docked footage card
        var (cardW, cardH) = GetCardSizeEstimate(_activeNode);
        double avgTrajX = trajPts is { Count: > 0 } ? (sumX / trajPts.Count) : (vw * 0.5);
        bool dockOnLeft = _isFlightListOpen || avgTrajX >= (vw * 0.5);

        double effectiveVw = _isFlightListOpen ? Math.Max(420.0, vw - 316.0) : vw;
        var fit = FlightMapEngine.ComputeTrajectoryFitWithCardClearance(
            _heroTrajectory,
            effectiveVw,
            vh,
            cardW,
            reserveCardOnLeft: dockOnLeft,
            paddingPx: 88.0);

        double rightSafe = _isFlightListOpen ? 326.0 : 16.0;
        double dockLeft = dockOnLeft ? 16.0 : Math.Max(16.0, vw - rightSafe - cardW);
        double dockTop = Math.Clamp((vh - cardH) * 0.45, 72.0, Math.Max(72.0, vh - 60.0 - cardH));

        GlidePreviewCardTo(dockLeft, dockTop, animate: true);
        AnimateCameraTo(fit.CenterLatitude, fit.CenterLongitude, fit.Zoom, durationMs: 360.0);
    }

    private void GlidePreviewCardTo(double targetLeft, double targetTop, bool animate)
    {
        double curLeft = Canvas.GetLeft(FlightPreviewCard);
        double curTop = Canvas.GetTop(FlightPreviewCard);

        if (!animate ||
            FlightPreviewCard.Visibility != Visibility.Visible ||
            double.IsNaN(curLeft) || double.IsNaN(curTop) ||
            (Math.Abs(curLeft - targetLeft) < 2.0 && Math.Abs(curTop - targetTop) < 2.0))
        {
            _isCardGliding = false;
            Canvas.SetLeft(FlightPreviewCard, targetLeft);
            Canvas.SetTop(FlightPreviewCard, targetTop);
            return;
        }

        _cardGlideFromLeft = curLeft;
        _cardGlideFromTop = curTop;
        _cardGlideToLeft = targetLeft;
        _cardGlideToTop = targetTop;
        _cardGlideStartTick = Environment.TickCount64;
        _isCardGliding = true;
        EnsureRenderLoopRunning();
    }

    private void ClampPreviewCardInsideViewport()
    {
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw <= 40 || vh <= 40) return;

        var (cardW, cardH) = GetCardSizeEstimate(_activeNode);
        double rightSafe = _isFlightListOpen ? 326.0 : 16.0;
        double maxLeft = Math.Max(16.0, vw - rightSafe - cardW);
        double maxTop = Math.Max(72.0, vh - 60.0 - cardH);

        double curLeft = double.IsNaN(Canvas.GetLeft(FlightPreviewCard)) ? 16.0 : Canvas.GetLeft(FlightPreviewCard);
        double curTop = double.IsNaN(Canvas.GetTop(FlightPreviewCard)) ? 72.0 : Canvas.GetTop(FlightPreviewCard);

        Canvas.SetLeft(FlightPreviewCard, Math.Clamp(curLeft, 16.0, maxLeft));
        Canvas.SetTop(FlightPreviewCard, Math.Clamp(curTop, 72.0, maxTop));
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
    // Pure-GPU Takeoff Radar Pulse (Runs in DWM Compositor — 0 C# Loop / 0 RAM)
    // =========================================================================

    private void StartGpuTakeoffPulse()
    {
        _isPulseShown = true;
        TakeoffPulseRing.Visibility = Visibility.Visible;
        UpdateGpuTakeoffPulsePosition();

        var visual = ElementCompositionPreview.GetElementVisual(TakeoffPulseRing);
        visual.CenterPoint = new Vector3(28f, 28f, 0f);
        var compositor = visual.Compositor;

        var easeOut = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.35f, 1.0f));

        var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.InsertKeyFrame(0.0f, new Vector3(0.36f, 0.36f, 1.0f));
        scaleAnim.InsertKeyFrame(1.0f, new Vector3(1.42f, 1.42f, 1.0f), easeOut);
        scaleAnim.Duration = TimeSpan.FromMilliseconds(1500);
        scaleAnim.IterationBehavior = AnimationIterationBehavior.Forever;

        var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
        opacityAnim.InsertKeyFrame(0.0f, 0.85f);
        opacityAnim.InsertKeyFrame(1.0f, 0.0f, easeOut);
        opacityAnim.Duration = TimeSpan.FromMilliseconds(1500);
        opacityAnim.IterationBehavior = AnimationIterationBehavior.Forever;

        visual.StartAnimation("Scale", scaleAnim);
        visual.StartAnimation("Opacity", opacityAnim);
    }

    private void UpdateGpuTakeoffPulsePosition()
    {
        if (!_isPulseShown) return;
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw <= 4 || vh <= 4) return;

        var (pulseX, pulseY) = TelemetryTrajectoryBuilder.ProjectToViewport(
            _pulseLat, _pulseLon, _centerLat, _centerLon, _zoom, vw, vh);
        Canvas.SetLeft(TakeoffPulseRing, pulseX - 28.0);
        Canvas.SetTop(TakeoffPulseRing, pulseY - 28.0);
    }

    private void StopGpuTakeoffPulse()
    {
        _isPulseShown = false;
        TakeoffPulseRing.Visibility = Visibility.Collapsed;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(TakeoffPulseRing);
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.Opacity = 1.0f;
            visual.Scale = Vector3.One;
        }
        catch
        {
        }
    }

    // =========================================================================
    // Asynchronous Trajectory Loading & Strictly-Finite Draw-In Animation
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
            var cachedHero = ViewModel.TryGetCachedFlightTrajectory(spotlight);
            if (cachedHero is not null)
            {
                OnHeroTrajectoryReady(node, spotlight, cachedHero);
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

                OnHeroTrajectoryReady(node, spotlight, loadedHero);
            }
            else
            {
                ClearHeroPolylinesOnly();
                _pendingPinnedAutoFrame = false;
                if (!node.IsCluster)
                {
                    ApplySingleTrajectoryStats(DroneTrajectorySummary.Empty);
                }
                else
                {
                    UpdateClusterTelemetryBanner(spotlight, isLoading: false, loaded: null);
                }
            }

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
                _pendingPinnedAutoFrame = false;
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

    private void OnHeroTrajectoryReady(FlightMapNode node, UnifiedFootageItem spotlight, DroneTrajectorySummary trajectory)
    {
        StartHeroTrajectoryAnimation(trajectory, spotlight);

        if (!node.IsCluster)
        {
            ApplySingleTrajectoryStats(trajectory);
        }
        else
        {
            UpdateClusterTelemetryBanner(spotlight, isLoading: false, loaded: trajectory);
        }

        // Automatically reposition card (and camera when clicked/pinned) so the flight path is never covered!
        if (_pendingPinnedAutoFrame && _isPreviewPinned)
        {
            AdjustCardAndCameraForPinnedTrajectory();
        }
        else if (!_isCardManuallyPositioned)
        {
            PositionPreviewCardForNode(node, animateGlide: true);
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
        UpdateGpuTakeoffPulsePosition();

        _heroAnimStartTick = Environment.TickCount64;
        _heroLastPolylineDrawTick = 0;
        _heroAnimDurationMs = FlightMapEngine.ComputeFlightRevealDurationMs(_heroTrajectory);
        _heroLastProgress = 0.0;
        _isHeroAnimating = true;
        _heroGhostDirty = true;
        _heroActiveDirty = true;

        HeroGhostPolyline.Opacity = 0.0;
        LandingEndDot.Visibility = Visibility.Collapsed;
        LandingEndDot.Opacity = 0.0;

        EnsureRenderLoopRunning();
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw > 4 && vh > 4)
        {
            RenderCurrentTrajectories(vw, vh, forceCameraRedraw: true);
        }
    }

    private void AddSecondaryAnimatedTrajectories(List<(UnifiedFootageItem Item, DroneTrajectorySummary Trajectory)> siblings)
    {
        ClearSecondaryTrajectories();
        long baseTick = Environment.TickCount64;

        for (int i = 0; i < siblings.Count; i++)
        {
            var (item, traj) = siblings[i];
            var activeBrush = SecondaryPathBrushes[i % SecondaryPathBrushes.Length];

            var casing = new Polyline
            {
                Stroke = SecondaryCasingBrush,
                StrokeThickness = 4.0,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            var active = new Polyline
            {
                Stroke = activeBrush,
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
                DurationMs = Math.Clamp(FlightMapEngine.ComputeFlightRevealDurationMs(traj) * 0.9, 750.0, 1500.0)
            });
        }

        if (_secondaryPaths.Count > 0)
        {
            EnsureRenderLoopRunning();
        }
    }

    private void MarkAllTrajectoriesDirty()
    {
        _heroGhostDirty = true;
        _heroActiveDirty = true;
        foreach (var sec in _secondaryPaths)
        {
            sec.HasRenderedFinalFrame = false;
        }
    }

    private void ClearSecondaryTrajectories()
    {
        foreach (var sec in _secondaryPaths)
        {
            sec.CasingLine.Points.Clear();
            sec.ActiveLine.Points.Clear();
        }
        _secondaryPaths.Clear();
        SecondaryTrajectoryCanvas.Children.Clear();
    }

    private void ClearHeroPolylinesOnly()
    {
        _heroTrajectory = DroneTrajectorySummary.Empty;
        _isHeroAnimating = false;
        _heroGhostDirty = false;
        _heroActiveDirty = false;
        _heroLastProgress = 0.0;

        HeroGhostPolyline.Points.Clear();
        HeroCasingPolyline.Points.Clear();
        HeroActivePolyline.Points.Clear();

        LandingEndDot.Visibility = Visibility.Collapsed;
        AnimatedDroneMarker.Visibility = Visibility.Collapsed;
    }

    private void ClearTrajectoryVisualsImmediate()
    {
        _isTrajectoryFadingOut = false;
        TrajectoryCanvas.Opacity = 1.0;
        StopGpuTakeoffPulse();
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
    // Strictly-Finite CompositionTarget.Rendering Animation Loop (0 Idle Cost!)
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
        bool cameraJustFinished = false;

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
                cameraJustFinished = true;
                _zoom = _camTargetZoom;
                (_centerLat, _centerLon) = TelemetryTrajectoryBuilder.NormalizedMercatorToLatLon(_camTargetNx, _camTargetNy);
                RebuildClustersAndMarkers(forceRebuild: false);
            }
            else if (Math.Abs(_zoom - _lastClusterZoom) >= 0.55)
            {
                RebuildClustersAndMarkers(forceRebuild: false);
            }
        }

        // 2. Smooth floating card glide transition
        if (_isCardGliding)
        {
            double gT = Math.Clamp((now - _cardGlideStartTick) / 195.0, 0.0, 1.0);
            double inv = 1.0 - gT;
            double eased = 1.0 - (inv * inv * inv);

            double left = _cardGlideFromLeft + ((_cardGlideToLeft - _cardGlideFromLeft) * eased);
            double top = _cardGlideFromTop + ((_cardGlideToTop - _cardGlideFromTop) * eased);
            Canvas.SetLeft(FlightPreviewCard, left);
            Canvas.SetTop(FlightPreviewCard, top);

            if (gT >= 1.0)
            {
                _isCardGliding = false;
            }
        }

        // 3. Smooth trajectory fade-out on hover exit
        if (_isTrajectoryFadingOut)
        {
            double fadeT = Math.Clamp((now - _fadeOutStartTick) / 180.0, 0.0, 1.0);
            TrajectoryCanvas.Opacity = 1.0 - fadeT;
            if (fadeT >= 1.0)
            {
                ClearTrajectoryVisualsImmediate();
            }
        }

        // 4. Advance finite hero & secondary path progress
        bool anySecondaryAnimating = false;
        if (!_isTrajectoryFadingOut)
        {
            if (_isHeroAnimating && _heroTrajectory.HasValidCoordinates)
            {
                double rawP = Math.Clamp((now - _heroAnimStartTick) / Math.Max(1.0, _heroAnimDurationMs), 0.0, 1.0);
                _heroLastProgress = rawP;
                _heroActiveDirty = true;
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
                        sec.HasRenderedFinalFrame = false;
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
            // During multi-zoom flight, ONLY reposition loaded tiles; fetch new target zoom tiles once camera lands!
            RefreshMapVisuals(fetchNewTiles: cameraJustFinished);
        }
        else
        {
            RenderCurrentTrajectories(vw, vh, forceCameraRedraw: false, nowOverride: now);
        }

        bool needsNextFrame = _isCameraAnimating ||
                              _isCardGliding ||
                              _isTrajectoryFadingOut ||
                              _isHeroAnimating ||
                              anySecondaryAnimating;

        if (!needsNextFrame)
        {
            StopRenderLoop();
        }
    }

    private void RenderCurrentTrajectories(double vw, double vh, bool forceCameraRedraw, long? nowOverride = null)
    {
        long now = nowOverride ?? Environment.TickCount64;

        if (forceCameraRedraw && _isPulseShown)
        {
            UpdateGpuTakeoffPulsePosition();
        }

        // Secondary cluster paths — skip once complete unless camera moved
        foreach (var sec in _secondaryPaths)
        {
            if (sec.IsComplete && sec.HasRenderedFinalFrame && !forceCameraRedraw)
            {
                continue;
            }

            double rawP = sec.IsComplete
                ? 1.0
                : Math.Clamp((now - sec.StartTick) / Math.Max(1.0, sec.DurationMs), 0.0, 1.0);

            if (rawP <= 0.001)
            {
                if (sec.ActiveLine.Points.Count > 0)
                {
                    sec.CasingLine.Points.Clear();
                    sec.ActiveLine.Points.Clear();
                }
                continue;
            }

            bool isFinalFrame = rawP >= 0.9999;
            if (!forceCameraRedraw && !isFinalFrame && (now - sec.LastDrawTick) < PolylineDrawThrottleMs)
            {
                continue;
            }

            var sample = FlightMapEngine.SampleAnimatedTrajectory(sec.Trajectory, rawP);
            if (sample is null) continue;

            var pts = ProjectPointsToPolyline(sample.RevealedPoints, vw, vh);
            sec.CasingLine.Points = ClonePointCollection(pts);
            sec.ActiveLine.Points = pts;
            sec.LastDrawTick = now;

            if (isFinalFrame)
            {
                sec.IsComplete = true;
                sec.HasRenderedFinalFrame = true;
            }
        }

        // Hero animated flight trajectory
        if (!_heroTrajectory.HasValidCoordinates)
        {
            return;
        }

        // Ghost full route guide: project ONCE per trajectory or camera move (never during draw-in!)
        if (_heroGhostDirty || forceCameraRedraw)
        {
            HeroGhostPolyline.Points = ProjectTrajectoryFull(_heroTrajectory.Points, vw, vh);
            _heroGhostDirty = false;
        }

        double ghostFade = Math.Clamp((now - _heroAnimStartTick) / 230.0, 0.0, 1.0);
        HeroGhostPolyline.Opacity = ghostFade * 0.55;

        if (!_heroActiveDirty && !forceCameraRedraw)
        {
            return;
        }

        double heroRawP = _isHeroAnimating
            ? Math.Clamp((now - _heroAnimStartTick) / Math.Max(1.0, _heroAnimDurationMs), 0.0, 1.0)
            : _heroLastProgress;

        var heroSample = FlightMapEngine.SampleAnimatedTrajectory(_heroTrajectory, heroRawP);
        if (heroSample is null) return;

        // Gliding directional drone chevron updates at full 60fps (cheap transform/position only)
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

        // Polyline D2D geometry redraw throttled cleanly (~30fps during active draw-in, immediate on final frame/camera move)
        bool isHeroFinal = heroRawP >= 0.9999 || !_isHeroAnimating;
        if (forceCameraRedraw || isHeroFinal || (now - _heroLastPolylineDrawTick) >= PolylineDrawThrottleMs)
        {
            var activePts = ProjectPointsToPolyline(heroSample.RevealedPoints, vw, vh);
            HeroCasingPolyline.Points = ClonePointCollection(activePts);
            HeroActivePolyline.Points = activePts;
            _heroLastPolylineDrawTick = now;

            if (isHeroFinal)
            {
                _heroActiveDirty = false;
            }
        }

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
                if ((dx * dx) + (dy * dy) < 2.25) continue;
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
        SmoothZoomByDeltaAt(zoomDelta, pt.Position.X, pt.Position.Y, durationMs: 120.0);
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
            RefreshMapVisuals(fetchNewTiles: true);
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
        SmoothZoomByDeltaAt(+1.4, pos.X, pos.Y, durationMs: 250.0);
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
        ResetTileSession();
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw > 4 && vh > 4)
        {
            UpdateSlippyTiles(vw, vh, fetchMissingTiles: true);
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
        SmoothZoomByDeltaAt(+1.0, vw * 0.5, vh * 0.5, durationMs: 170.0);
    }

    private void OnZoomOutClicked(object sender, RoutedEventArgs e)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        SmoothZoomByDeltaAt(-1.0, vw * 0.5, vh * 0.5, durationMs: 170.0);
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
            if (_isCardManuallyPositioned)
            {
                ClampPreviewCardInsideViewport();
            }
            else
            {
                PositionPreviewCardForNode(_activeNode, animateGlide: true);
            }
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
        _isCardManuallyPositioned = false;
        UpdatePinnedCardButtonsVisibility();
        UpdateStatusHintPill();

        var (vw, vh) = GetEffectiveViewportSize();
        var (cardW, cardH) = GetCardSizeEstimate(_activeNode);
        bool dockLeft = _isFlightListOpen ||
                        (double.IsNaN(Canvas.GetLeft(FlightPreviewCard)) || Canvas.GetLeft(FlightPreviewCard) < (vw * 0.45));

        double effectiveVw = _isFlightListOpen ? Math.Max(420.0, vw - 316.0) : vw;
        var fit = FlightMapEngine.ComputeTrajectoryFitWithCardClearance(
            _heroTrajectory,
            effectiveVw,
            vh,
            cardW,
            reserveCardOnLeft: dockLeft,
            paddingPx: 88.0);

        double rightSafe = _isFlightListOpen ? 326.0 : 16.0;
        double dockLeftX = dockLeft ? 16.0 : Math.Max(16.0, vw - rightSafe - cardW);
        double dockTopY = Math.Clamp((vh - cardH) * 0.45, 72.0, Math.Max(72.0, vh - 60.0 - cardH));

        GlidePreviewCardTo(dockLeftX, dockTopY, animate: true);
        AnimateCameraTo(fit.CenterLatitude, fit.CenterLongitude, fit.Zoom, durationMs: 360.0);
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

        var existingNode = _visibleNodes.FirstOrDefault(n =>
            n.Items.Any(i => string.Equals(i.UniqueKey, item.UniqueKey, StringComparison.Ordinal)));

        _pendingPinnedAutoFrame = true;
        if (existingNode is not null)
        {
            ActivateNodePreview(existingNode, pinned: true, preferredSpotlight: item);
        }
        else
        {
            AnimateCameraTo(item.Latitude!.Value, item.Longitude!.Value, Math.Max(_zoom, 16.0), durationMs: 360.0);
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
            ClearImageSource(target);
            return;
        }

        if (string.Equals(target.Tag as string, path, StringComparison.OrdinalIgnoreCase) && target.Source is not null)
        {
            return;
        }

        try
        {
            var bmp = new BitmapImage { DecodePixelWidth = decodeWidth };
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            target.Source = bmp;
            target.Tag = path;
        }
        catch
        {
            ClearImageSource(target);
        }
    }

    private static void ClearImageSource(Image target)
    {
        target.Source = null;
        target.Tag = null;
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

    private static bool IsInsideControl<T>(DependencyObject? child) where T : DependencyObject
    {
        var cur = child;
        while (cur is not null)
        {
            if (cur is T) return true;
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
