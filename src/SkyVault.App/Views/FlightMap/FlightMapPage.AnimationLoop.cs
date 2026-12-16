using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Windows.Foundation;

namespace SkyVault.App.Views;

public sealed partial class FlightMapPage
{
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
}
