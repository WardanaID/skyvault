using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SkyVault.App.Helpers;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Views;

public sealed partial class FlightMapPage
{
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
        FlightPreviewCard.SetPinnedButtonsVisible(_isPreviewPinned);
    }
}
