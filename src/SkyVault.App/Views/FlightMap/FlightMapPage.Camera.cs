using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using SkyVault.Core.Services;

namespace SkyVault.App.Views;

public sealed partial class FlightMapPage
{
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
}
