using System.Globalization;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public enum FlightNodeSourceCategory
{
    SyncedBoth,
    CloudOnly,
    MemoryCardOnly,
    Mixed
}

public sealed class FlightMapNode
{
    public required string NodeKey { get; init; }
    public required double AnchorLatitude { get; init; }
    public required double AnchorLongitude { get; init; }
    public required double ScreenX { get; init; }
    public required double ScreenY { get; init; }
    public required double MinLatitude { get; init; }
    public required double MaxLatitude { get; init; }
    public required double MinLongitude { get; init; }
    public required double MaxLongitude { get; init; }
    public required double GeographicSpanMeters { get; init; }
    public required IReadOnlyList<UnifiedFootageItem> Items { get; init; }
    public required UnifiedFootageItem PrimaryItem { get; init; }
    public required FlightNodeSourceCategory SourceCategory { get; init; }
    public bool HasAnyTrajectory { get; init; }

    public bool IsCluster => Items.Count > 1;
    public int Count => Items.Count;
    public bool CanZoomToSeparate => IsCluster && GeographicSpanMeters >= 4.0;
}

public readonly record struct FlightMapCameraTarget(
    double CenterLatitude,
    double CenterLongitude,
    double Zoom);

public readonly record struct AnimatedTrajectoryPoint(
    double Latitude,
    double Longitude);

public sealed class AnimatedTrajectorySample
{
    public required IReadOnlyList<AnimatedTrajectoryPoint> RevealedPoints { get; init; }
    public required double TipLatitude { get; init; }
    public required double TipLongitude { get; init; }
    public required double TipHeadingDegrees { get; init; }
    public double? TipRelativeAltitudeMeters { get; init; }
    public required double RevealedDistanceMeters { get; init; }
    public required double EasedProgress { get; init; }
    public required bool IsComplete { get; init; }
}

public readonly record struct PopoverPlacement(
    double Left,
    double Top,
    bool PlacedOnLeft,
    bool HasTrajectoryOverlap = false);

public readonly record struct ScreenRect(
    double Left,
    double Top,
    double Width,
    double Height)
{
    public double Right => Left + Width;
    public double Bottom => Top + Height;
}

/// <summary>
/// Pure geospatial clustering, camera framing, trajectory simplification, smooth animation sampling,
/// and smart popover layout engine for the Flight Map ("Peta Penerbangan") feature.
/// </summary>
public static class FlightMapEngine
{
    public const double FlightMapMinZoom = 2.0;
    public const double FlightMapMaxZoom = 19.5;

    /// <summary>
    /// Validates raster slippy-map tile payloads (PNG, JPEG, GIF, WebP).
    /// Note: Valid 256x256 uniform ocean/land PNG tiles from OpenStreetMap can be as small as ~70–103 bytes,
    /// so validation checks genuine raster image signatures rather than an arbitrary large byte-length cutoff.
    /// </summary>
    public static bool IsValidRasterTileBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 48) return false;

        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            return true;
        }

        // JPEG: FF D8 FF
        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return true;
        }

        // WebP: RIFF....WEBP
        if (bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return true;
        }

        // GIF87a / GIF89a
        if (bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'8')
        {
            return true;
        }

        return false;
    }

    public static List<UnifiedFootageItem> FilterMappedItems(
        IEnumerable<UnifiedFootageItem>? catalog,
        FlightMapSourceFilter sourceFilter = FlightMapSourceFilter.All,
        string? searchQuery = null,
        string languageCode = "id-ID")
    {
        if (catalog is null)
        {
            return [];
        }

        var query = catalog.Where(i => i.HasGpsCoordinates);

        query = sourceFilter switch
        {
            FlightMapSourceFilter.Cloud => query.Where(i => i.HasCloudCopy),
            FlightMapSourceFilter.MemoryCard => query.Where(i => i.HasLocalSource),
            _ => query
        };

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var tokens = searchQuery.Trim().Split(
                [' ', ','],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (tokens.Length > 0)
            {
                var searchCulture = languageCode.StartsWith("id", StringComparison.OrdinalIgnoreCase)
                    ? new CultureInfo("id-ID")
                    : new CultureInfo("en-US");

                query = query.Where(i =>
                {
                    string dateIso = i.CaptureTimeLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    string dateLocalized = i.CaptureTimeLocal.ToString("dddd dd MMM yyyy", searchCulture);
                    return tokens.All(token =>
                        i.FileName.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                        (i.LocationName?.Contains(token, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (i.SessionLabel?.Contains(token, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (i.CloudFolderPath?.Contains(token, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (i.CloudAccountEmail?.Contains(token, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        dateIso.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                        dateLocalized.Contains(token, StringComparison.OrdinalIgnoreCase));
                });
            }
        }

        return query
            .OrderByDescending(i => i.CaptureTimeLocal)
            .ThenByDescending(i => i.HasSrt)
            .ThenBy(i => i.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static List<FlightMapNode> BuildScreenClusters(
        IReadOnlyList<UnifiedFootageItem>? mappedItems,
        double centerLat,
        double centerLon,
        double zoom,
        double viewportWidth,
        double viewportHeight,
        double baseClusterRadiusPx = 30.0)
    {
        if (mappedItems is null || mappedItems.Count == 0 || viewportWidth <= 4 || viewportHeight <= 4)
        {
            return [];
        }

        // Shrink merge radius slightly at high zoom so nearby takeoff points separate effortlessly
        double effectiveRadius = zoom >= 17.5
            ? Math.Max(14.0, baseClusterRadiusPx * 0.55)
            : (zoom >= 15.5 ? baseClusterRadiusPx * 0.78 : baseClusterRadiusPx);
        double radiusSq = effectiveRadius * effectiveRadius;

        // Pre-project all valid items once
        var projected = new List<(UnifiedFootageItem Item, double Lat, double Lon, double Px, double Py)>(mappedItems.Count);
        foreach (var item in mappedItems)
        {
            if (!item.HasGpsCoordinates) continue;
            double lat = item.Latitude!.Value;
            double lon = item.Longitude!.Value;
            var (px, py) = TelemetryTrajectoryBuilder.ProjectToViewport(
                lat, lon, centerLat, centerLon, zoom, viewportWidth, viewportHeight);
            projected.Add((item, lat, lon, px, py));
        }

        if (projected.Count == 0)
        {
            return [];
        }

        // Greedy screen-space clustering prioritizing trajectory-bearing & newest clips as cluster seeds
        var ordered = projected
            .OrderByDescending(p => p.Item.HasSrt)
            .ThenByDescending(p => p.Item.CaptureTimeLocal)
            .ThenBy(p => p.Item.UniqueKey, StringComparer.Ordinal)
            .ToList();

        var buckets = new List<ClusterBucket>();

        foreach (var entry in ordered)
        {
            ClusterBucket? bestBucket = null;
            double bestDistSq = radiusSq;

            foreach (var bucket in buckets)
            {
                double dx = entry.Px - bucket.MeanPx;
                double dy = entry.Py - bucket.MeanPy;
                double dSq = (dx * dx) + (dy * dy);
                if (dSq <= bestDistSq)
                {
                    bestDistSq = dSq;
                    bestBucket = bucket;
                }
            }

            if (bestBucket is not null)
            {
                bestBucket.Add(entry.Item, entry.Lat, entry.Lon, entry.Px, entry.Py);
            }
            else
            {
                var created = new ClusterBucket();
                created.Add(entry.Item, entry.Lat, entry.Lon, entry.Px, entry.Py);
                buckets.Add(created);
            }
        }

        var nodes = new List<FlightMapNode>(buckets.Count);
        foreach (var b in buckets)
        {
            var itemsSorted = b.Items
                .OrderByDescending(i => i.HasSrt)
                .ThenByDescending(i => i.CaptureTimeLocal)
                .ThenBy(i => i.FileName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var primary = itemsSorted[0];
            double spanMeters = TelemetryTrajectoryBuilder.HaversineMeters(b.MinLat, b.MinLon, b.MaxLat, b.MaxLon);

            // When a node represents a single clip OR tightly co-located clips (<= 5m), anchor at the exact first GPS point
            // so the marker aligns pixel-perfectly with the start of the flight path.
            double anchorLat;
            double anchorLon;
            if (itemsSorted.Count == 1 || spanMeters <= 5.0)
            {
                anchorLat = primary.Latitude!.Value;
                anchorLon = primary.Longitude!.Value;
            }
            else
            {
                anchorLat = b.SumLat / b.Items.Count;
                anchorLon = b.SumLon / b.Items.Count;
            }

            var (screenX, screenY) = TelemetryTrajectoryBuilder.ProjectToViewport(
                anchorLat, anchorLon, centerLat, centerLon, zoom, viewportWidth, viewportHeight);

            string nodeKey = itemsSorted.Count == 1
                ? $"PIN::{primary.UniqueKey}"
                : $"CLUSTER::{string.Join("|", itemsSorted.Select(i => i.UniqueKey).OrderBy(k => k, StringComparer.Ordinal))}";

            nodes.Add(new FlightMapNode
            {
                NodeKey = nodeKey,
                AnchorLatitude = anchorLat,
                AnchorLongitude = anchorLon,
                ScreenX = screenX,
                ScreenY = screenY,
                MinLatitude = b.MinLat,
                MaxLatitude = b.MaxLat,
                MinLongitude = b.MinLon,
                MaxLongitude = b.MaxLon,
                GeographicSpanMeters = spanMeters,
                Items = itemsSorted,
                PrimaryItem = primary,
                SourceCategory = ClassifyNodeSource(itemsSorted),
                HasAnyTrajectory = itemsSorted.Any(i => i.HasSrt)
            });
        }

        return nodes;
    }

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
    /// Downsamples dense 30fps/60fps drone telemetry tracks to at most <paramref name="maxPoints"/>
    /// while preserving exact start/end fixes, turn waypoints, headings, and cumulative distances.
    /// </summary>
    public static DroneTrajectorySummary SimplifyTrajectoryForRendering(
        DroneTrajectorySummary? trajectory,
        int maxPoints = 480)
    {
        if (trajectory is null || !trajectory.HasValidCoordinates)
        {
            return DroneTrajectorySummary.Empty;
        }

        var pts = trajectory.Points;
        if (pts.Count <= Math.Max(16, maxPoints))
        {
            return trajectory;
        }

        double minStepMeters = Math.Max(0.45, trajectory.TotalPathLengthMeters / Math.Max(120, maxPoints * 0.85));
        var reduced = new List<DroneTrajectoryPoint>(Math.Min(pts.Count, maxPoints + 8))
        {
            pts[0]
        };

        var lastKept = pts[0];
        for (int i = 1; i < pts.Count - 1; i++)
        {
            var cur = pts[i];
            double distDelta = cur.CumulativeDistanceMeters - lastKept.CumulativeDistanceMeters;
            double headingDelta = Math.Abs(((cur.HeadingDegrees - lastKept.HeadingDegrees + 540.0) % 360.0) - 180.0);

            if (distDelta >= minStepMeters || (distDelta >= 0.35 && headingDelta >= 12.0))
            {
                reduced.Add(cur);
                lastKept = cur;
            }
        }

        var finalPt = pts[^1];
        if (reduced[^1].PointIndex != finalPt.PointIndex)
        {
            reduced.Add(finalPt);
        }

        // Hard safety stride if an exceptionally windy flight still exceeds maxPoints
        if (reduced.Count > maxPoints)
        {
            var strided = new List<DroneTrajectoryPoint>(maxPoints) { reduced[0] };
            double step = (reduced.Count - 1.0) / (maxPoints - 1.0);
            for (int k = 1; k < maxPoints - 1; k++)
            {
                int idx = (int)Math.Round(k * step);
                if (idx > 0 && idx < reduced.Count - 1 && reduced[idx].PointIndex != strided[^1].PointIndex)
                {
                    strided.Add(reduced[idx]);
                }
            }
            strided.Add(reduced[^1]);
            reduced = strided;
        }

        return new DroneTrajectorySummary
        {
            Points = reduced,
            MinLatitude = trajectory.MinLatitude,
            MaxLatitude = trajectory.MaxLatitude,
            MinLongitude = trajectory.MinLongitude,
            MaxLongitude = trajectory.MaxLongitude,
            CenterLatitude = trajectory.CenterLatitude,
            CenterLongitude = trajectory.CenterLongitude,
            SpanMeters = trajectory.SpanMeters,
            TotalPathLengthMeters = trajectory.TotalPathLengthMeters
        };
    }

    /// <summary>
    /// Computes an adaptive reveal duration so short flights remain expressive and long flights stay crisp.
    /// </summary>
    public static double ComputeFlightRevealDurationMs(DroneTrajectorySummary? trajectory)
    {
        if (trajectory is null || !trajectory.HasValidCoordinates || trajectory.TotalPathLengthMeters < 2.0)
        {
            return 650.0;
        }

        double computed = 780.0 + (Math.Sqrt(trajectory.TotalPathLengthMeters) * 28.0);
        return Math.Clamp(computed, 850.0, 1850.0);
    }

    /// <summary>
    /// Responsive-start, silky-deceleration easing curve for progressive flight path reveal.
    /// </summary>
    public static double EaseFlightReveal(double normalizedProgress)
    {
        double t = Math.Clamp(normalizedProgress, 0.0, 1.0);
        double inv = 1.0 - t;
        double cubicOut = 1.0 - (inv * inv * inv);
        return (0.22 * t) + (0.78 * cubicOut);
    }

    /// <summary>
    /// Samples the revealed slice of a flight trajectory at <paramref name="normalizedProgress"/> in [0, 1],
    /// advancing smoothly by cumulative ground distance so hovering pauses never cause animation stalls.
    /// </summary>
    public static AnimatedTrajectorySample? SampleAnimatedTrajectory(
        DroneTrajectorySummary? trajectory,
        double normalizedProgress)
    {
        if (trajectory is null || !trajectory.HasValidCoordinates)
        {
            return null;
        }

        var pts = trajectory.Points;
        double clampedRaw = Math.Clamp(normalizedProgress, 0.0, 1.0);
        double eased = EaseFlightReveal(clampedRaw);

        var first = pts[0];
        if (pts.Count == 1 || eased <= 0.0001)
        {
            return new AnimatedTrajectorySample
            {
                RevealedPoints = [new AnimatedTrajectoryPoint(first.Latitude, first.Longitude)],
                TipLatitude = first.Latitude,
                TipLongitude = first.Longitude,
                TipHeadingDegrees = first.HeadingDegrees,
                TipRelativeAltitudeMeters = first.RelativeAltitudeMeters,
                RevealedDistanceMeters = 0.0,
                EasedProgress = eased,
                IsComplete = pts.Count == 1 && clampedRaw >= 0.999
            };
        }

        var last = pts[^1];
        if (clampedRaw >= 0.9999 || eased >= 0.9999)
        {
            var allPts = new List<AnimatedTrajectoryPoint>(pts.Count);
            for (int i = 0; i < pts.Count; i++)
            {
                allPts.Add(new AnimatedTrajectoryPoint(pts[i].Latitude, pts[i].Longitude));
            }

            return new AnimatedTrajectorySample
            {
                RevealedPoints = allPts,
                TipLatitude = last.Latitude,
                TipLongitude = last.Longitude,
                TipHeadingDegrees = last.HeadingDegrees,
                TipRelativeAltitudeMeters = last.RelativeAltitudeMeters,
                RevealedDistanceMeters = trajectory.TotalPathLengthMeters,
                EasedProgress = 1.0,
                IsComplete = true
            };
        }

        double totalDist = trajectory.TotalPathLengthMeters;
        if (totalDist < 1.0)
        {
            // Hover-in-place clip: advance cleanly by index
            double scaledIdx = eased * (pts.Count - 1);
            int idx = Math.Clamp((int)Math.Floor(scaledIdx), 0, pts.Count - 2);
            double localT = Math.Clamp(scaledIdx - idx, 0.0, 1.0);
            return BuildInterpolatedSample(pts, idx, localT, eased);
        }

        double targetDist = eased * totalDist;

        // Binary search for largest i where pts[i].CumulativeDistanceMeters <= targetDist
        int low = 0;
        int high = pts.Count - 2;
        int segIdx = 0;

        while (low <= high)
        {
            int mid = low + ((high - low) / 2);
            if (pts[mid].CumulativeDistanceMeters <= targetDist)
            {
                segIdx = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        var p0 = pts[segIdx];
        var p1 = pts[segIdx + 1];
        double segLen = p1.CumulativeDistanceMeters - p0.CumulativeDistanceMeters;
        double segT = segLen > 1e-6
            ? Math.Clamp((targetDist - p0.CumulativeDistanceMeters) / segLen, 0.0, 1.0)
            : 0.0;

        return BuildInterpolatedSample(pts, segIdx, segT, eased);
    }

    public static double? ComputeMaxRelativeAltitude(DroneTrajectorySummary? trajectory)
    {
        if (trajectory is null || !trajectory.HasValidCoordinates)
        {
            return null;
        }

        double? maxAlt = null;
        foreach (var pt in trajectory.Points)
        {
            if (pt.RelativeAltitudeMeters.HasValue)
            {
                if (!maxAlt.HasValue || pt.RelativeAltitudeMeters.Value > maxAlt.Value)
                {
                    maxAlt = pt.RelativeAltitudeMeters.Value;
                }
            }
        }
        return maxAlt;
    }

    public static string FormatDistanceCompact(double meters, bool isIndonesian)
    {
        if (meters >= 1000.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{meters / 1000.0:0.00} km");
        }
        if (meters >= 2.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{meters:0} m");
        }
        return isIndonesian ? "Posisi Hover" : "Hover Point";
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

    private static double ComputeIntersectionArea(ScreenRect a, ScreenRect b)
    {
        double xOverlap = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
        if (xOverlap <= 0) return 0.0;
        double yOverlap = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        if (yOverlap <= 0) return 0.0;
        return xOverlap * yOverlap;
    }

    private static AnimatedTrajectorySample BuildInterpolatedSample(
        IReadOnlyList<DroneTrajectoryPoint> pts,
        int segIdx,
        double segT,
        double easedProgress)
    {
        var p0 = pts[segIdx];
        var p1 = pts[segIdx + 1];

        double dLon = ((p1.Longitude - p0.Longitude + 540.0) % 360.0) - 180.0;
        double tipLat = p0.Latitude + ((p1.Latitude - p0.Latitude) * segT);
        double tipLon = NormalizeLon(p0.Longitude + (dLon * segT));

        double segMeters = TelemetryTrajectoryBuilder.HaversineMeters(p0.Latitude, p0.Longitude, p1.Latitude, p1.Longitude);
        double tipHeading = segMeters >= 0.45
            ? TelemetryTrajectoryBuilder.ComputeBearingDegrees(p0.Latitude, p0.Longitude, p1.Latitude, p1.Longitude)
            : TelemetryTrajectoryBuilder.InterpolateAngleDegrees(p0.HeadingDegrees, p1.HeadingDegrees, segT);

        double? tipAlt = p0.RelativeAltitudeMeters.HasValue && p1.RelativeAltitudeMeters.HasValue
            ? p0.RelativeAltitudeMeters.Value + ((p1.RelativeAltitudeMeters.Value - p0.RelativeAltitudeMeters.Value) * segT)
            : (p0.RelativeAltitudeMeters ?? p1.RelativeAltitudeMeters);

        double revealedDist = p0.CumulativeDistanceMeters + ((p1.CumulativeDistanceMeters - p0.CumulativeDistanceMeters) * segT);

        var revealed = new List<AnimatedTrajectoryPoint>(segIdx + 2);
        for (int i = 0; i <= segIdx; i++)
        {
            revealed.Add(new AnimatedTrajectoryPoint(pts[i].Latitude, pts[i].Longitude));
        }
        revealed.Add(new AnimatedTrajectoryPoint(tipLat, tipLon));

        return new AnimatedTrajectorySample
        {
            RevealedPoints = revealed,
            TipLatitude = tipLat,
            TipLongitude = tipLon,
            TipHeadingDegrees = tipHeading,
            TipRelativeAltitudeMeters = tipAlt,
            RevealedDistanceMeters = revealedDist,
            EasedProgress = easedProgress,
            IsComplete = false
        };
    }

    private static FlightNodeSourceCategory ClassifyNodeSource(IReadOnlyList<UnifiedFootageItem> items)
    {
        bool anyCloudOnly = false;
        bool anyLocalOnly = false;
        bool anyBoth = false;

        foreach (var item in items)
        {
            if (item.HasCloudCopy && item.HasLocalSource)
            {
                anyBoth = true;
            }
            else if (item.HasCloudCopy)
            {
                anyCloudOnly = true;
            }
            else if (item.HasLocalSource)
            {
                anyLocalOnly = true;
            }
        }

        if (anyCloudOnly && !anyLocalOnly && !anyBoth) return FlightNodeSourceCategory.CloudOnly;
        if (anyLocalOnly && !anyCloudOnly && !anyBoth) return FlightNodeSourceCategory.MemoryCardOnly;
        if (anyBoth && !anyCloudOnly && !anyLocalOnly) return FlightNodeSourceCategory.SyncedBoth;
        return FlightNodeSourceCategory.Mixed;
    }

    private static double NormalizeLon(double lon)
    {
        double norm = (lon + 180.0) % 360.0;
        if (norm < 0) norm += 360.0;
        return norm - 180.0;
    }

    private sealed class ClusterBucket
    {
        public List<UnifiedFootageItem> Items { get; } = [];
        public double SumLat { get; private set; }
        public double SumLon { get; private set; }
        public double SumPx { get; private set; }
        public double SumPy { get; private set; }
        public double MinLat { get; private set; } = double.MaxValue;
        public double MaxLat { get; private set; } = double.MinValue;
        public double MinLon { get; private set; } = double.MaxValue;
        public double MaxLon { get; private set; } = double.MinValue;

        public double MeanPx => SumPx / Items.Count;
        public double MeanPy => SumPy / Items.Count;

        public void Add(UnifiedFootageItem item, double lat, double lon, double px, double py)
        {
            Items.Add(item);
            SumLat += lat;
            SumLon += lon;
            SumPx += px;
            SumPy += py;
            if (lat < MinLat) MinLat = lat;
            if (lat > MaxLat) MaxLat = lat;
            if (lon < MinLon) MinLon = lon;
            if (lon > MaxLon) MaxLon = lon;
        }
    }
}
