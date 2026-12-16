using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Views;

public sealed partial class FlightMapPage
{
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
}
