using System.ComponentModel;
using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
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

        FlightPreviewCard.PlaySingleFootageTapped += OnPlaySingleFootageTapped;
        FlightPreviewCard.PlaySingleFootageClicked += OnPlaySingleFootageClicked;
        FlightPreviewCard.FocusSingleTrajectoryClicked += OnFocusSingleTrajectoryClicked;
        FlightPreviewCard.ReplaySingleAnimationClicked += OnReplaySingleAnimationClicked;
        FlightPreviewCard.ZoomClusterClicked += OnZoomClusterClicked;
        FlightPreviewCard.CyclePreviewCardPositionClicked += OnCyclePreviewCardPositionClicked;
        FlightPreviewCard.ClosePinnedPreviewClicked += OnClosePinnedPreviewClicked;
        FlightPreviewCard.InteractiveHandPointerEntered += OnInteractiveHandPointerEntered;
        FlightPreviewCard.InteractiveHandPointerExited += OnInteractiveHandPointerExited;
        FlightPreviewCard.ClusterItemsScrollViewChanged += OnClusterItemsScrollViewChanged;
        FlightPreviewCard.ClusterLoadMoreClicked += OnClusterLoadMoreClicked;

        FlightListDrawer.CloseRequested += OnCloseFlightListDrawerClicked;
        FlightListDrawer.ItemPointerEntered += OnDrawerItemPointerEntered;
        FlightListDrawer.ItemPointerExited += OnDrawerItemPointerExited;
        FlightListDrawer.ItemTapped += OnDrawerItemTapped;
        FlightListDrawer.ItemDoubleTapped += OnDrawerItemDoubleTapped;

        EmptyStateOverlay.ResetFiltersClicked += OnResetMapFiltersClicked;
        EmptyStateOverlay.GoToAccountsClicked += OnGoToAccountsClicked;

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
        ClearImageSource(FlightPreviewCard.SingleThumbnail);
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
        if (string.IsNullOrWhiteSpace(path))
        {
            ClearImageSource(target);
            return;
        }

        if (string.Equals(target.Tag as string, path, StringComparison.OrdinalIgnoreCase) && target.Source is not null)
        {
            return;
        }

        var cachedBmp = ThumbnailBitmapCache.Shared.GetOrCreate(path);
        if (cachedBmp is not null)
        {
            target.Source = cachedBmp;
            target.Tag = path;
            return;
        }

        ClearImageSource(target);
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
