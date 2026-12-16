using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public static partial class FlightMapEngine
{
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

    private static double NormalizeLon(double lon)
    {
        double norm = (lon + 180.0) % 360.0;
        if (norm < 0) norm += 360.0;
        return norm - 180.0;
    }
}
