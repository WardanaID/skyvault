using System.ComponentModel;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Views;

public sealed partial class FlightMapPage
{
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
}
