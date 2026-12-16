using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using SkyVault.App.Services;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Controls;

public sealed partial class TelemetryMiniMapControl
{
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
}
