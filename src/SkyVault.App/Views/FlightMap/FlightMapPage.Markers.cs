using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using SkyVault.App.Helpers;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Views;

public sealed partial class FlightMapPage
{
    private sealed class MarkerVisualEntry
    {
        public required FlightMapNode Node { get; set; }
        public required Grid RootElement { get; init; }
        public required Ellipse HaloEllipse { get; init; }
        public double HalfSize { get; init; }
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
}
