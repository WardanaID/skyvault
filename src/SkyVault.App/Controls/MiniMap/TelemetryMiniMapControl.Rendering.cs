using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkyVault.Core.Services;
using Windows.Foundation;

namespace SkyVault.App.Controls;

public sealed partial class TelemetryMiniMapControl
{
    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = e.NewSize.Width;
        double h = e.NewSize.Height;
        if (w <= 2 || h <= 2) return;

        ViewportClipGrid.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, w, h)
        };

        DrawTacticalGrid(w, h);

        if (!_isAnimatingSize)
        {
            RecalculateAutoFitIfEnabled(w, h);
            RefreshAllVisuals(updateTiles: true);
        }
    }

    private void RecalculateAutoFitIfEnabled(double vw, double vh)
    {
        if (!_isAutoFit || !_trajectory.HasValidCoordinates) return;

        _centerLat = _trajectory.CenterLatitude;
        _centerLon = _trajectory.CenterLongitude;
        _zoom = TelemetryTrajectoryBuilder.ComputeAutoFitZoom(
            _trajectory,
            vw,
            vh,
            paddingPx: _isExpanded ? 34.0 : 24.0);
    }

    private void RefreshAllVisuals(bool updateTiles)
    {
        if (!_trajectory.HasValidCoordinates) return;

        ReprojectVectorsOnly();
        if (updateTiles)
        {
            UpdateSlippyTiles();
        }
    }

    private void ReprojectVectorsOnly()
    {
        if (!_trajectory.HasValidCoordinates) return;

        var (vw, vh) = GetEffectiveViewportSize();
        if (vw <= 4 || vh <= 4) return;

        var pts = _trajectory.Points;
        var fullPointCollection = new PointCollection();
        var fullCasingCollection = new PointCollection();

        double lastPx = double.NaN;
        double lastPy = double.NaN;

        for (int i = 0; i < pts.Count; i++)
        {
            var (px, py) = TelemetryTrajectoryBuilder.ProjectToViewport(
                pts[i].Latitude,
                pts[i].Longitude,
                _centerLat,
                _centerLon,
                _zoom,
                vw,
                vh);

            bool isEndpoint = (i == 0) || (i == pts.Count - 1);
            if (!isEndpoint && !double.IsNaN(lastPx))
            {
                double dx = px - lastPx;
                double dy = py - lastPy;
                if ((dx * dx) + (dy * dy) < 1.44)
                {
                    continue;
                }
            }

            var pt = new Point(px, py);
            fullPointCollection.Add(pt);
            fullCasingCollection.Add(pt);
            lastPx = px;
            lastPy = py;
        }

        FullPathCasingPolyline.Points = fullCasingCollection;
        FullPathPolyline.Points = fullPointCollection;

        // Home marker at first GPS fix
        var home = pts[0];
        var (homeX, homeY) = TelemetryTrajectoryBuilder.ProjectToViewport(
            home.Latitude,
            home.Longitude,
            _centerLat,
            _centerLon,
            _zoom,
            vw,
            vh);
        Canvas.SetLeft(HomeMarkerBadge, homeX - 8.0);
        Canvas.SetTop(HomeMarkerBadge, homeY - 8.0);
        HomeMarkerBadge.Visibility = Visibility.Visible;

        // End point marker if drone moved meaningfully
        if (pts.Count >= 2 && _trajectory.SpanMeters >= 3.0)
        {
            var end = pts[^1];
            var (endX, endY) = TelemetryTrajectoryBuilder.ProjectToViewport(
                end.Latitude,
                end.Longitude,
                _centerLat,
                _centerLon,
                _zoom,
                vw,
                vh);
            Canvas.SetLeft(EndPointDot, endX - 3.5);
            Canvas.SetTop(EndPointDot, endY - 3.5);
            EndPointDot.Visibility = Visibility.Visible;
        }
        else
        {
            EndPointDot.Visibility = Visibility.Collapsed;
        }

        // Traveled path + live drone position & heading
        var pose = _currentPose ?? TelemetryTrajectoryBuilder.InterpolateAt(_trajectory, TimeSpan.Zero);
        if (pose is { } activePose)
        {
            var traveledCollection = new PointCollection();
            var traveledCasing = new PointCollection();
            double prevTx = double.NaN;
            double prevTy = double.NaN;

            int maxIdx = Math.Clamp(activePose.ActivePointIndex, 0, pts.Count - 1);
            for (int i = 0; i <= maxIdx; i++)
            {
                var (tx, ty) = TelemetryTrajectoryBuilder.ProjectToViewport(
                    pts[i].Latitude,
                    pts[i].Longitude,
                    _centerLat,
                    _centerLon,
                    _zoom,
                    vw,
                    vh);

                if (i > 0 && !double.IsNaN(prevTx))
                {
                    double dx = tx - prevTx;
                    double dy = ty - prevTy;
                    if ((dx * dx) + (dy * dy) < 1.44)
                    {
                        continue;
                    }
                }

                var tPt = new Point(tx, ty);
                traveledCollection.Add(tPt);
                traveledCasing.Add(tPt);
                prevTx = tx;
                prevTy = ty;
            }

            var (droneX, droneY) = TelemetryTrajectoryBuilder.ProjectToViewport(
                activePose.Latitude,
                activePose.Longitude,
                _centerLat,
                _centerLon,
                _zoom,
                vw,
                vh);

            var livePt = new Point(droneX, droneY);
            traveledCollection.Add(livePt);
            traveledCasing.Add(livePt);

            TraveledPathCasingPolyline.Points = traveledCasing;
            TraveledPathPolyline.Points = traveledCollection;

            Canvas.SetLeft(DroneMarkerContainer, droneX - 14.0);
            Canvas.SetTop(DroneMarkerContainer, droneY - 14.0);
            DroneHeadingRotate.Angle = activePose.HeadingDegrees;
            DroneMarkerContainer.Visibility = Visibility.Visible;
        }

        // Update dynamic scale bars
        var (compactBarW, compactLabel) = TelemetryTrajectoryBuilder.ComputeNiceScaleBar(_centerLat, _zoom, maxBarWidthPx: 44.0);
        CompactScaleBarLine.Width = compactBarW;
        CompactScaleText.Text = compactLabel;

        var (expandedBarW, expandedLabel) = TelemetryTrajectoryBuilder.ComputeNiceScaleBar(_centerLat, _zoom, maxBarWidthPx: 58.0);
        ExpandedScaleBarLine.Width = expandedBarW;
        ExpandedScaleText.Text = expandedLabel;
    }

    private void DrawTacticalGrid(double w, double h)
    {
        TacticalGridCanvas.Children.Clear();
        const double Step = 34.0;
        bool isLight = ActualTheme == ElementTheme.Light;
        TileCanvas.Opacity = isLight ? 0.98 : 0.88;

        var gridBrush = new SolidColorBrush(
            isLight
                ? Windows.UI.Color.FromArgb(0x26, 0x02, 0x84, 0xC7)
                : Windows.UI.Color.FromArgb(0x18, 0x38, 0xBD, 0xF8));

        for (double x = Step; x < w; x += Step)
        {
            TacticalGridCanvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Line
            {
                X1 = x,
                Y1 = 0,
                X2 = x,
                Y2 = h,
                Stroke = gridBrush,
                StrokeThickness = 1
            });
        }

        for (double y = Step; y < h; y += Step)
        {
            TacticalGridCanvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Line
            {
                X1 = 0,
                Y1 = y,
                X2 = w,
                Y2 = y,
                Stroke = gridBrush,
                StrokeThickness = 1
            });
        }
    }

    private void ClearVectorVisuals()
    {
        FullPathCasingPolyline.Points.Clear();
        FullPathPolyline.Points.Clear();
        TraveledPathCasingPolyline.Points.Clear();
        TraveledPathPolyline.Points.Clear();
        HomeMarkerBadge.Visibility = Visibility.Collapsed;
        EndPointDot.Visibility = Visibility.Collapsed;
        DroneMarkerContainer.Visibility = Visibility.Collapsed;
    }
}
