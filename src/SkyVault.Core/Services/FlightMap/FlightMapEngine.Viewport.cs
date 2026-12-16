using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public static partial class FlightMapEngine
{
    public static FlightMapCameraTarget ComputeBoundsFit(
        IEnumerable<(double Latitude, double Longitude)>? coordinates,
        double viewportWidth,
        double viewportHeight,
        double paddingPx = 84.0,
        double defaultSinglePointZoom = 15.8,
        double minZoom = FlightMapMinZoom,
        double maxZoom = 17.6)
    {
        if (coordinates is null || viewportWidth <= 10 || viewportHeight <= 10)
        {
            // Default centered cleanly over Indonesian archipelago when no coordinates exist
            return new FlightMapCameraTarget(-2.5, 118.0, 4.8);
        }

        double minLat = double.MaxValue;
        double maxLat = double.MinValue;
        double minLon = double.MaxValue;
        double maxLon = double.MinValue;
        int count = 0;

        foreach (var (lat, lon) in coordinates)
        {
            if (double.IsNaN(lat) || double.IsNaN(lon) || Math.Abs(lat) > 90.0 || Math.Abs(lon) > 180.0)
            {
                continue;
            }
            if (Math.Abs(lat) <= 0.0001 && Math.Abs(lon) <= 0.0001)
            {
                continue;
            }

            if (lat < minLat) minLat = lat;
            if (lat > maxLat) maxLat = lat;
            if (lon < minLon) minLon = lon;
            if (lon > maxLon) maxLon = lon;
            count++;
        }

        if (count == 0)
        {
            return new FlightMapCameraTarget(-2.5, 118.0, 4.8);
        }

        var (nxMin, nyMax) = TelemetryTrajectoryBuilder.LatLonToNormalizedMercator(minLat, minLon);
        var (nxMax, nyMin) = TelemetryTrajectoryBuilder.LatLonToNormalizedMercator(maxLat, maxLon);

        double centerNx = (nxMin + nxMax) * 0.5;
        double centerNy = (nyMin + nyMax) * 0.5;
        var (centerLat, centerLon) = TelemetryTrajectoryBuilder.NormalizedMercatorToLatLon(centerNx, centerNy);

        double spanMeters = TelemetryTrajectoryBuilder.HaversineMeters(minLat, minLon, maxLat, maxLon);
        if (count == 1 || spanMeters < 8.0)
        {
            return new FlightMapCameraTarget(
                centerLat,
                centerLon,
                Math.Clamp(defaultSinglePointZoom, minZoom, maxZoom));
        }

        double dNx = Math.Abs(nxMax - nxMin);
        double dNy = Math.Abs(nyMax - nyMin);

        double availW = Math.Max(64.0, viewportWidth - (paddingPx * 2.0));
        double availH = Math.Max(64.0, viewportHeight - (paddingPx * 2.0));

        double zoomX = dNx > 1e-9 ? Math.Log2(availW / (256.0 * dNx)) : maxZoom;
        double zoomY = dNy > 1e-9 ? Math.Log2(availH / (256.0 * dNy)) : maxZoom;
        double fitZoom = Math.Clamp(Math.Min(zoomX, zoomY), minZoom, maxZoom);

        return new FlightMapCameraTarget(centerLat, centerLon, fitZoom);
    }

    public static FlightMapCameraTarget ComputeTrajectoryFit(
        DroneTrajectorySummary trajectory,
        double viewportWidth,
        double viewportHeight,
        double paddingPx = 96.0)
    {
        if (!trajectory.HasValidCoordinates)
        {
            return new FlightMapCameraTarget(-2.5, 118.0, 4.8);
        }

        var coords = new (double, double)[]
        {
            (trajectory.MinLatitude, trajectory.MinLongitude),
            (trajectory.MaxLatitude, trajectory.MaxLongitude)
        };

        return ComputeBoundsFit(
            coords,
            viewportWidth,
            viewportHeight,
            paddingPx: paddingPx,
            defaultSinglePointZoom: 17.2,
            minZoom: FlightMapMinZoom,
            maxZoom: 18.2);
    }

    /// <summary>
    /// Computes an ideal camera target that frames a trajectory cleanly inside the unobstructed portion
    /// of the map viewport beside a docked footage preview card (used when clicking/pinning a flight).
    /// </summary>
    public static FlightMapCameraTarget ComputeTrajectoryFitWithCardClearance(
        DroneTrajectorySummary trajectory,
        double viewportWidth,
        double viewportHeight,
        double cardWidth,
        bool reserveCardOnLeft,
        double paddingPx = 86.0)
    {
        if (!trajectory.HasValidCoordinates || viewportWidth <= 100 || viewportHeight <= 100)
        {
            return ComputeTrajectoryFit(trajectory, viewportWidth, viewportHeight, paddingPx);
        }

        double reservedPx = Math.Min(cardWidth + 32.0, viewportWidth * 0.42);
        double openWidth = Math.Max(180.0, viewportWidth - reservedPx);

        var baseFit = ComputeBoundsFit(
            [
                (trajectory.MinLatitude, trajectory.MinLongitude),
                (trajectory.MaxLatitude, trajectory.MaxLongitude)
            ],
            openWidth,
            viewportHeight,
            paddingPx: paddingPx,
            defaultSinglePointZoom: 16.8,
            minZoom: FlightMapMinZoom,
            maxZoom: 18.0);

        // Shift camera center horizontally so the trajectory lands in the middle of the open half, opposite the card
        double worldPx = 256.0 * Math.Pow(2.0, baseFit.Zoom);
        double shiftPx = reserveCardOnLeft ? -(reservedPx * 0.5) : (reservedPx * 0.5);
        var (nx, ny) = TelemetryTrajectoryBuilder.LatLonToNormalizedMercator(baseFit.CenterLatitude, baseFit.CenterLongitude);
        double shiftedNx = nx + (shiftPx / worldPx);
        var (shiftedLat, shiftedLon) = TelemetryTrajectoryBuilder.NormalizedMercatorToLatLon(shiftedNx, ny);

        return new FlightMapCameraTarget(shiftedLat, shiftedLon, baseFit.Zoom);
    }

    public static PopoverPlacement ComputePopoverPlacement(
        double anchorX,
        double anchorY,
        double cardWidth,
        double cardHeight,
        double viewportWidth,
        double viewportHeight,
        double topSafeMargin = 72.0,
        double bottomSafeMargin = 58.0,
        double sideSafeMargin = 16.0,
        double pinGapPx = 20.0)
    {
        double maxLeft = Math.Max(sideSafeMargin, viewportWidth - cardWidth - sideSafeMargin);
        double maxTop = Math.Max(topSafeMargin, viewportHeight - cardHeight - bottomSafeMargin);

        double preferredRight = anchorX + pinGapPx;
        double preferredLeft = anchorX - pinGapPx - cardWidth;

        bool placeLeft;
        double left;

        if (preferredRight + cardWidth <= viewportWidth - sideSafeMargin)
        {
            placeLeft = false;
            left = preferredRight;
        }
        else if (preferredLeft >= sideSafeMargin)
        {
            placeLeft = true;
            left = preferredLeft;
        }
        else
        {
            // Tight viewport: choose side with more room and clamp inside safe horizontal margin
            placeLeft = anchorX > (viewportWidth * 0.5);
            left = Math.Clamp(placeLeft ? preferredLeft : preferredRight, sideSafeMargin, maxLeft);
        }

        double idealTop = anchorY - (cardHeight * 0.42);
        double top = Math.Clamp(idealTop, topSafeMargin, maxTop);

        return new PopoverPlacement(left, top, placeLeft, HasTrajectoryOverlap: false);
    }

    /// <summary>
    /// Evaluates candidate positions around the flight trajectory and safe viewport edges,
    /// selecting the placement that minimizes (ideally eliminates) overlap with the flight path
    /// and takeoff pin while staying strictly inside safe HUD margins.
    /// </summary>
    public static PopoverPlacement ComputeTrajectoryAwarePopoverPlacement(
        double anchorX,
        double anchorY,
        IReadOnlyList<(double X, double Y)>? trajectoryScreenPoints,
        double cardWidth,
        double cardHeight,
        double viewportWidth,
        double viewportHeight,
        double topSafeMargin = 72.0,
        double bottomSafeMargin = 60.0,
        double leftSafeMargin = 16.0,
        double rightSafeMargin = 16.0,
        double gapPx = 22.0)
    {
        if (trajectoryScreenPoints is null || trajectoryScreenPoints.Count < 2)
        {
            double usableRightW = Math.Max(cardWidth + leftSafeMargin + 8.0, viewportWidth - Math.Max(0.0, rightSafeMargin - leftSafeMargin));
            return ComputePopoverPlacement(
                anchorX, anchorY, cardWidth, cardHeight,
                usableRightW, viewportHeight,
                topSafeMargin, bottomSafeMargin, leftSafeMargin, gapPx);
        }

        double minLeft = leftSafeMargin;
        double maxLeft = Math.Max(minLeft, viewportWidth - rightSafeMargin - cardWidth);
        double minTop = topSafeMargin;
        double maxTop = Math.Max(minTop, viewportHeight - bottomSafeMargin - cardHeight);

        double trajMinX = anchorX;
        double trajMaxX = anchorX;
        double trajMinY = anchorY;
        double trajMaxY = anchorY;

        for (int i = 0; i < trajectoryScreenPoints.Count; i++)
        {
            var (px, py) = trajectoryScreenPoints[i];
            if (px < trajMinX) trajMinX = px;
            if (px > trajMaxX) trajMaxX = px;
            if (py < trajMinY) trajMinY = py;
            if (py > trajMaxY) trajMaxY = py;
        }

        // Clamp trajectory bbox to viewport when computing nearby anchors so off-screen tails don't push candidates absurdly far
        double visMinX = Math.Clamp(trajMinX, minLeft, viewportWidth - rightSafeMargin);
        double visMaxX = Math.Clamp(trajMaxX, minLeft, viewportWidth - rightSafeMargin);
        double visMinY = Math.Clamp(trajMinY, minTop, viewportHeight - bottomSafeMargin);
        double visMaxY = Math.Clamp(trajMaxY, minTop, viewportHeight - bottomSafeMargin);
        double trajCenterX = (visMinX + visMaxX) * 0.5;
        double trajCenterY = (visMinY + visMaxY) * 0.5;

        var trajBBox = new ScreenRect(
            visMinX - 10.0,
            visMinY - 10.0,
            Math.Max(20.0, (visMaxX - visMinX) + 20.0),
            Math.Max(20.0, (visMaxY - visMinY) + 20.0));

        // Build diverse candidate slots: 4 sides around trajectory, 2 sides around takeoff anchor, and 4 safe viewport corners
        var candidates = new (double Left, double Top)[]
        {
            // Right / Left of trajectory bounding box
            (visMaxX + gapPx, trajCenterY - (cardHeight * 0.5)),
            (visMinX - gapPx - cardWidth, trajCenterY - (cardHeight * 0.5)),
            // Above / Below trajectory bounding box
            (trajCenterX - (cardWidth * 0.5), visMinY - gapPx - cardHeight),
            (trajCenterX - (cardWidth * 0.5), visMaxY + gapPx),
            // Right / Left of anchor at top or bottom of trajectory (great for diagonal paths!)
            (anchorX + gapPx, visMinY - gapPx - cardHeight),
            (anchorX - gapPx - cardWidth, visMinY - gapPx - cardHeight),
            (anchorX + gapPx, visMaxY + gapPx),
            (anchorX - gapPx - cardWidth, visMaxY + gapPx),
            // Safe docked viewport corners (left-top, left-bottom, right-top, right-bottom)
            (minLeft, minTop),
            (minLeft, maxTop),
            (maxLeft, minTop),
            (maxLeft, maxTop)
        };

        // Subsample up to 96 points along trajectory for ultra-fast exact polyline hit scoring
        int stride = Math.Max(1, trajectoryScreenPoints.Count / 96);

        double bestScore = double.MaxValue;
        double bestLeft = minLeft;
        double bestTop = minTop;
        bool bestHasOverlap = true;

        foreach (var raw in candidates)
        {
            double cLeft = Math.Clamp(raw.Left, minLeft, maxLeft);
            double cTop = Math.Clamp(raw.Top, minTop, maxTop);
            var paddedCard = new ScreenRect(cLeft - 10.0, cTop - 10.0, cardWidth + 20.0, cardHeight + 20.0);

            int hitPoints = 0;
            int sampledCount = 0;
            for (int i = 0; i < trajectoryScreenPoints.Count; i += stride)
            {
                var (px, py) = trajectoryScreenPoints[i];
                sampledCount++;
                if (px >= paddedCard.Left && px <= paddedCard.Right &&
                    py >= paddedCard.Top && py <= paddedCard.Bottom)
                {
                    hitPoints++;
                }
            }

            // Also always check final endpoint
            var lastPt = trajectoryScreenPoints[^1];
            if (lastPt.X >= paddedCard.Left && lastPt.X <= paddedCard.Right &&
                lastPt.Y >= paddedCard.Top && lastPt.Y <= paddedCard.Bottom)
            {
                hitPoints += 2;
            }

            bool coversAnchor = anchorX >= paddedCard.Left && anchorX <= paddedCard.Right &&
                                anchorY >= paddedCard.Top && anchorY <= paddedCard.Bottom;

            double bboxOverlapArea = ComputeIntersectionArea(paddedCard, trajBBox);
            double cardCenterX = cLeft + (cardWidth * 0.5);
            double cardCenterY = cTop + (cardHeight * 0.5);
            double distToAnchor = Math.Sqrt(
                ((cardCenterX - anchorX) * (cardCenterX - anchorX)) +
                ((cardCenterY - anchorY) * (cardCenterY - anchorY)));

            // Strongly prioritize zero polyline hits & zero anchor occlusion, then minimal bbox overlap, then proximity
            double score = (hitPoints * 50_000.0)
                         + (coversAnchor ? 120_000.0 : 0.0)
                         + (bboxOverlapArea * 1.2)
                         + (distToAnchor * 0.35);

            if (score < bestScore)
            {
                bestScore = score;
                bestLeft = cLeft;
                bestTop = cTop;
                bestHasOverlap = hitPoints > 0 || coversAnchor;
            }
        }

        bool placedOnLeft = (bestLeft + (cardWidth * 0.5)) < anchorX;
        return new PopoverPlacement(bestLeft, bestTop, placedOnLeft, bestHasOverlap);
    }

    private static double ComputeIntersectionArea(ScreenRect a, ScreenRect b)
    {
        double xOverlap = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
        if (xOverlap <= 0) return 0.0;
        double yOverlap = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        if (yOverlap <= 0) return 0.0;
        return xOverlap * yOverlap;
    }
}
