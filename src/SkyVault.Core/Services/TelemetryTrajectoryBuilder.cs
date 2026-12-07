using System.Globalization;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

/// <summary>
/// Builds drone flight trajectories from parsed .SRT telemetry frames, computes smooth real-time
/// pose interpolation (position + heading), and provides Web Mercator viewport projection &amp; zoom math.
/// </summary>
public static class TelemetryTrajectoryBuilder
{
    public const double MinZoomLevel = 3.0;
    public const double MaxZoomLevel = 20.5;
    private const double MaxMercatorLatitude = 85.05112878;
    private const double EarthRadiusMeters = 6_371_000.0;
    private const double MinHeadingStepMeters = 0.45;

    private static readonly double[] NiceScaleStepsMeters =
    [
        2, 5, 10, 20, 25, 50, 100, 200, 250, 500,
        1_000, 2_000, 5_000, 10_000, 20_000, 50_000, 100_000
    ];

    public static DroneTrajectorySummary Build(IReadOnlyList<TelemetryFrame>? frames)
    {
        if (frames is null || frames.Count == 0)
        {
            return DroneTrajectorySummary.Empty;
        }

        var validFrames = new List<TelemetryFrame>(frames.Count);
        foreach (var f in frames)
        {
            if (f.HasGps)
            {
                validFrames.Add(f);
            }
        }

        if (validFrames.Count == 0)
        {
            return DroneTrajectorySummary.Empty;
        }

        int count = validFrames.Count;
        var headings = new double[count];
        double lastHeading = 0.0;

        // Precompute smooth forward headings using a small spatial lookahead so hovering GPS jitter doesn't spin the drone marker
        for (int i = 0; i < count; i++)
        {
            double latA = validFrames[i].Latitude!.Value;
            double lonA = validFrames[i].Longitude!.Value;
            bool foundLookahead = false;

            for (int j = i + 1; j < count; j++)
            {
                double latB = validFrames[j].Latitude!.Value;
                double lonB = validFrames[j].Longitude!.Value;
                if (HaversineMeters(latA, lonA, latB, lonB) >= MinHeadingStepMeters)
                {
                    lastHeading = ComputeBearingDegrees(latA, lonA, latB, lonB);
                    foundLookahead = true;
                    break;
                }
            }

            if (!foundLookahead && i > 0)
            {
                // Keep last stable heading when hovering at end of flight
            }

            headings[i] = lastHeading;
        }

        var points = new List<DroneTrajectoryPoint>(count);
        double minLat = double.MaxValue;
        double maxLat = double.MinValue;
        double minLon = double.MaxValue;
        double maxLon = double.MinValue;
        double cumulativeMeters = 0.0;

        for (int i = 0; i < count; i++)
        {
            var vf = validFrames[i];
            double lat = vf.Latitude!.Value;
            double lon = vf.Longitude!.Value;

            if (i > 0)
            {
                var prev = validFrames[i - 1];
                double step = HaversineMeters(prev.Latitude!.Value, prev.Longitude!.Value, lat, lon);
                if (step > 0.05)
                {
                    cumulativeMeters += step;
                }
            }

            if (lat < minLat) minLat = lat;
            if (lat > maxLat) maxLat = lat;
            if (lon < minLon) minLon = lon;
            if (lon > maxLon) maxLon = lon;

            points.Add(new DroneTrajectoryPoint(
                PointIndex: i,
                FrameIndex: vf.Index,
                Timestamp: vf.StartTime,
                Latitude: lat,
                Longitude: lon,
                RelativeAltitudeMeters: vf.RelativeAltitudeMeters,
                HeadingDegrees: headings[i],
                CumulativeDistanceMeters: cumulativeMeters));
        }

        double centerLat = (minLat + maxLat) * 0.5;
        double centerLon = (minLon + maxLon) * 0.5;
        double spanMeters = HaversineMeters(minLat, minLon, maxLat, maxLon);

        return new DroneTrajectorySummary
        {
            Points = points,
            MinLatitude = minLat,
            MaxLatitude = maxLat,
            MinLongitude = minLon,
            MaxLongitude = maxLon,
            CenterLatitude = centerLat,
            CenterLongitude = centerLon,
            SpanMeters = spanMeters,
            TotalPathLengthMeters = cumulativeMeters
        };
    }

    public static DroneMapPose? InterpolateAt(DroneTrajectorySummary? trajectory, TimeSpan position)
    {
        if (trajectory is null || !trajectory.HasValidCoordinates)
        {
            return null;
        }

        var pts = trajectory.Points;
        var home = pts[0];

        if (pts.Count == 1 || position <= home.Timestamp)
        {
            return new DroneMapPose(
                Latitude: home.Latitude,
                Longitude: home.Longitude,
                HeadingDegrees: home.HeadingDegrees,
                ActivePointIndex: 0,
                RelativeAltitudeMeters: home.RelativeAltitudeMeters,
                DistanceFromHomeMeters: 0.0,
                TraveledPathMeters: 0.0);
        }

        var last = pts[^1];
        if (position >= last.Timestamp)
        {
            double endHomeDist = HaversineMeters(home.Latitude, home.Longitude, last.Latitude, last.Longitude);
            return new DroneMapPose(
                Latitude: last.Latitude,
                Longitude: last.Longitude,
                HeadingDegrees: last.HeadingDegrees,
                ActivePointIndex: pts.Count - 1,
                RelativeAltitudeMeters: last.RelativeAltitudeMeters,
                DistanceFromHomeMeters: endHomeDist,
                TraveledPathMeters: last.CumulativeDistanceMeters);
        }

        // Binary search for largest index i where pts[i].Timestamp <= position
        int low = 0;
        int high = pts.Count - 2;
        int idx = 0;

        while (low <= high)
        {
            int mid = low + ((high - low) / 2);
            if (pts[mid].Timestamp <= position)
            {
                idx = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        var p0 = pts[idx];
        var p1 = pts[idx + 1];
        double dtSec = (p1.Timestamp - p0.Timestamp).TotalSeconds;
        double t = dtSec > 0.0001
            ? Math.Clamp((position - p0.Timestamp).TotalSeconds / dtSec, 0.0, 1.0)
            : 0.0;

        double dLon = ShortestLongitudeDelta(p0.Longitude, p1.Longitude);
        double lat = p0.Latitude + ((p1.Latitude - p0.Latitude) * t);
        double lon = NormalizeLongitude(p0.Longitude + (dLon * t));

        double segMeters = HaversineMeters(p0.Latitude, p0.Longitude, p1.Latitude, p1.Longitude);
        double heading = segMeters >= MinHeadingStepMeters
            ? ComputeBearingDegrees(p0.Latitude, p0.Longitude, p1.Latitude, p1.Longitude)
            : InterpolateAngleDegrees(p0.HeadingDegrees, p1.HeadingDegrees, t);

        double? alt = p0.RelativeAltitudeMeters.HasValue && p1.RelativeAltitudeMeters.HasValue
            ? p0.RelativeAltitudeMeters.Value + ((p1.RelativeAltitudeMeters.Value - p0.RelativeAltitudeMeters.Value) * t)
            : (p0.RelativeAltitudeMeters ?? p1.RelativeAltitudeMeters);

        double distFromHome = HaversineMeters(home.Latitude, home.Longitude, lat, lon);
        double traveled = p0.CumulativeDistanceMeters + ((p1.CumulativeDistanceMeters - p0.CumulativeDistanceMeters) * t);

        return new DroneMapPose(
            Latitude: lat,
            Longitude: lon,
            HeadingDegrees: heading,
            ActivePointIndex: idx,
            RelativeAltitudeMeters: alt,
            DistanceFromHomeMeters: distFromHome,
            TraveledPathMeters: traveled);
    }

    public static (double Nx, double Ny) LatLonToNormalizedMercator(double latitude, double longitude)
    {
        double clampedLat = Math.Clamp(latitude, -MaxMercatorLatitude, MaxMercatorLatitude);
        double normLon = NormalizeLongitude(longitude);

        double nx = (normLon + 180.0) / 360.0;
        double latRad = clampedLat * (Math.PI / 180.0);
        double sinLat = Math.Sin(latRad);
        double ny = 0.5 - (Math.Log((1.0 + sinLat) / (1.0 - sinLat)) / (4.0 * Math.PI));

        return (Math.Clamp(nx, 0.0, 1.0), Math.Clamp(ny, 0.0, 1.0));
    }

    public static (double Latitude, double Longitude) NormalizedMercatorToLatLon(double nx, double ny)
    {
        double clampedNx = nx - Math.Floor(nx);
        if (clampedNx < 0) clampedNx += 1.0;
        double clampedNy = Math.Clamp(ny, 0.0, 1.0);

        double lon = (clampedNx * 360.0) - 180.0;
        double n = Math.PI - (2.0 * Math.PI * clampedNy);
        double lat = (180.0 / Math.PI) * Math.Atan(0.5 * (Math.Exp(n) - Math.Exp(-n)));

        return (Math.Clamp(lat, -MaxMercatorLatitude, MaxMercatorLatitude), NormalizeLongitude(lon));
    }

    public static (double X, double Y) ProjectToViewport(
        double latitude,
        double longitude,
        double centerLatitude,
        double centerLongitude,
        double zoom,
        double viewportWidth,
        double viewportHeight)
    {
        var (nx, ny) = LatLonToNormalizedMercator(latitude, longitude);
        var (cnx, cny) = LatLonToNormalizedMercator(centerLatitude, centerLongitude);

        double worldPixels = 256.0 * Math.Pow(2.0, zoom);
        double dx = nx - cnx;
        if (dx > 0.5) dx -= 1.0;
        else if (dx < -0.5) dx += 1.0;

        double x = (viewportWidth * 0.5) + (dx * worldPixels);
        double y = (viewportHeight * 0.5) + ((ny - cny) * worldPixels);
        return (x, y);
    }

    public static double ComputeAutoFitZoom(
        DroneTrajectorySummary trajectory,
        double viewportWidth,
        double viewportHeight,
        double paddingPx = 28.0,
        double defaultHoverZoom = 17.4,
        double maxAutoFitZoom = 18.2)
    {
        if (!trajectory.HasValidCoordinates || viewportWidth <= 10 || viewportHeight <= 10)
        {
            return 16.5;
        }

        // If hovering in place (< 3 meters bounding box), show a crisp local neighborhood radius
        if (trajectory.SpanMeters < 3.0)
        {
            return Math.Clamp(defaultHoverZoom, MinZoomLevel, maxAutoFitZoom);
        }

        var (nxMin, nyMax) = LatLonToNormalizedMercator(trajectory.MinLatitude, trajectory.MinLongitude);
        var (nxMax, nyMin) = LatLonToNormalizedMercator(trajectory.MaxLatitude, trajectory.MaxLongitude);

        double dNx = Math.Abs(nxMax - nxMin);
        double dNy = Math.Abs(nyMax - nyMin);

        double availW = Math.Max(36.0, viewportWidth - (paddingPx * 2.0));
        double availH = Math.Max(36.0, viewportHeight - (paddingPx * 2.0));

        double zoomX = dNx > 1e-9 ? Math.Log2(availW / (256.0 * dNx)) : maxAutoFitZoom;
        double zoomY = dNy > 1e-9 ? Math.Log2(availH / (256.0 * dNy)) : maxAutoFitZoom;

        return Math.Clamp(Math.Min(zoomX, zoomY), MinZoomLevel, maxAutoFitZoom);
    }

    public static (double CenterLatitude, double CenterLongitude) ComputeCursorAnchoredCenter(
        double currentCenterLat,
        double currentCenterLon,
        double oldZoom,
        double newZoom,
        double cursorX,
        double cursorY,
        double viewportWidth,
        double viewportHeight)
    {
        var (cnx, cny) = LatLonToNormalizedMercator(currentCenterLat, currentCenterLon);
        double oldWorldPx = 256.0 * Math.Pow(2.0, oldZoom);
        double newWorldPx = 256.0 * Math.Pow(2.0, newZoom);

        double offsetX = cursorX - (viewportWidth * 0.5);
        double offsetY = cursorY - (viewportHeight * 0.5);

        double targetNx = cnx + (offsetX / oldWorldPx);
        double targetNy = cny + (offsetY / oldWorldPx);

        double newCenterNx = targetNx - (offsetX / newWorldPx);
        double newCenterNy = targetNy - (offsetY / newWorldPx);

        return NormalizedMercatorToLatLon(newCenterNx, newCenterNy);
    }

    public static (double WidthPx, string Label) ComputeNiceScaleBar(
        double centerLatitude,
        double zoom,
        double maxBarWidthPx = 62.0)
    {
        double clampedLat = Math.Clamp(centerLatitude, -MaxMercatorLatitude, MaxMercatorLatitude);
        double metersPerPixel = (156543.03392 * Math.Cos(clampedLat * (Math.PI / 180.0))) / Math.Pow(2.0, zoom);
        if (metersPerPixel <= 0.0001) metersPerPixel = 0.05;

        double chosenMeters = NiceScaleStepsMeters[0];
        foreach (double step in NiceScaleStepsMeters)
        {
            if ((step / metersPerPixel) <= maxBarWidthPx)
            {
                chosenMeters = step;
            }
            else
            {
                break;
            }
        }

        double widthPx = Math.Clamp(chosenMeters / metersPerPixel, 18.0, maxBarWidthPx + 12.0);
        string label = chosenMeters >= 1000.0
            ? string.Create(CultureInfo.InvariantCulture, $"{chosenMeters / 1000.0:0.#} km")
            : string.Create(CultureInfo.InvariantCulture, $"{chosenMeters:0} m");

        return (widthPx, label);
    }

    public static double ComputeBearingDegrees(double lat1, double lon1, double lat2, double lon2)
    {
        double phi1 = DegreesToRadians(lat1);
        double phi2 = DegreesToRadians(lat2);
        double dLambda = DegreesToRadians(ShortestLongitudeDelta(lon1, lon2));

        double y = Math.Sin(dLambda) * Math.Cos(phi2);
        double x = (Math.Cos(phi1) * Math.Sin(phi2)) - (Math.Sin(phi1) * Math.Cos(phi2) * Math.Cos(dLambda));
        double theta = Math.Atan2(y, x);
        return ((theta * (180.0 / Math.PI)) + 360.0) % 360.0;
    }

    public static double InterpolateAngleDegrees(double fromDeg, double toDeg, double t)
    {
        double diff = ((toDeg - fromDeg + 540.0) % 360.0) - 180.0;
        return ((fromDeg + (diff * Math.Clamp(t, 0.0, 1.0))) + 360.0) % 360.0;
    }

    public static double HaversineMeters(double lat1, double lon1, double lat2, double lon2)
    {
        double dLat = DegreesToRadians(lat2 - lat1);
        double dLon = DegreesToRadians(ShortestLongitudeDelta(lon1, lon2));
        double a = (Math.Sin(dLat * 0.5) * Math.Sin(dLat * 0.5)) +
                   (Math.Cos(DegreesToRadians(lat1)) * Math.Cos(DegreesToRadians(lat2)) *
                    Math.Sin(dLon * 0.5) * Math.Sin(dLon * 0.5));
        double c = 2.0 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(Math.Max(0.0, 1.0 - a)));
        return EarthRadiusMeters * c;
    }

    private static double ShortestLongitudeDelta(double lon1, double lon2)
    {
        double diff = ((lon2 - lon1 + 540.0) % 360.0) - 180.0;
        return diff;
    }

    private static double NormalizeLongitude(double lon)
    {
        double norm = ((lon + 180.0) % 360.0);
        if (norm < 0) norm += 360.0;
        return norm - 180.0;
    }

    private static double DegreesToRadians(double deg) => deg * (Math.PI / 180.0);
}
