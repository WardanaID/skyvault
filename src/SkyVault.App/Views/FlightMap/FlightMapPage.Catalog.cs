using System.Globalization;
using Microsoft.UI.Xaml;
using SkyVault.App.Controls;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Views;

public sealed partial class FlightMapPage
{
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

        FlightListDrawer.SetItems(_filteredMappedItems);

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
        bool hasUnfilteredFlights = _allGeolocatedItems.Count > 0;
        bool hasActiveFilter = _sourceFilter != FlightMapSourceFilter.All || !string.IsNullOrWhiteSpace(ViewModel.SearchQuery);
        EmptyStateOverlay.UpdateState(isEmpty, isFilteredEmpty: hasUnfilteredFlights && hasActiveFilter, loc);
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
}
