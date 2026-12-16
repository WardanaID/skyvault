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
