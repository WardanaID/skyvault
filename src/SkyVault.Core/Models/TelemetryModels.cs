namespace SkyVault.Core.Models;

public sealed class TelemetryFrame
{
    public int Index { get; init; }
    public TimeSpan StartTime { get; init; }
    public TimeSpan EndTime { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public double? RelativeAltitudeMeters { get; init; }
    public double? AbsoluteAltitudeMeters { get; init; }
    public double? DistanceMeters { get; init; }
    public double? SpeedMps { get; init; }
    public double? VerticalSpeedMps { get; init; }
    public int? Iso { get; init; }
    public string? Shutter { get; init; }
    public double? FNumber { get; init; }
    public double? Ev { get; init; }
    public double? FocalLengthMm { get; init; }

    public bool HasGps => Latitude.HasValue && Longitude.HasValue &&
                          !double.IsNaN(Latitude.Value) && !double.IsNaN(Longitude.Value) &&
                          Math.Abs(Latitude.Value) <= 90.0 && Math.Abs(Longitude.Value) <= 180.0 &&
                          (Math.Abs(Latitude.Value) > 0.0001 || Math.Abs(Longitude.Value) > 0.0001);
}

public readonly record struct DroneTrajectoryPoint(
    int PointIndex,
    int FrameIndex,
    TimeSpan Timestamp,
    double Latitude,
    double Longitude,
    double? RelativeAltitudeMeters,
    double HeadingDegrees,
    double CumulativeDistanceMeters);

public readonly record struct DroneMapPose(
    double Latitude,
    double Longitude,
    double HeadingDegrees,
    int ActivePointIndex,
    double? RelativeAltitudeMeters,
    double DistanceFromHomeMeters,
    double TraveledPathMeters);

public sealed class DroneTrajectorySummary
{
    public static DroneTrajectorySummary Empty { get; } = new();

    public IReadOnlyList<DroneTrajectoryPoint> Points { get; init; } = [];
    public double MinLatitude { get; init; }
    public double MaxLatitude { get; init; }
    public double MinLongitude { get; init; }
    public double MaxLongitude { get; init; }
    public double CenterLatitude { get; init; }
    public double CenterLongitude { get; init; }
    public double SpanMeters { get; init; }
    public double TotalPathLengthMeters { get; init; }

    public bool HasValidCoordinates => Points.Count > 0;
    public DroneTrajectoryPoint? HomePoint => Points.Count > 0 ? Points[0] : null;
}
