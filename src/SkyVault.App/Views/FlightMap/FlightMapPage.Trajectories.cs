using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Views;

public sealed partial class FlightMapPage
{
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
                    FlightPreviewCard.ShowSingleTrajectoryLoading();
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
}
