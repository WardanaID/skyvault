using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class TelemetryTrajectoryBuilderTests
{
    [Fact]
    public void Build_SkipsPreLockZeroGpsAndComputesBoundsPathAndHeadings()
    {
        const string srt = """
            1
            00:00:00,000 --> 00:00:01,000
            [iso : 100] [latitude: 0.000000] [longitude: 0.000000] [rel_alt: 0.0]

            2
            00:00:01,000 --> 00:00:02,000
            [iso : 100] [latitude: -8.848000] [longitude: 115.160000] [rel_alt: 10.0]

            3
            00:00:02,000 --> 00:00:03,000
            [iso : 100] [latitude: -8.848000] [longitude: 115.161000] [rel_alt: 20.0]

            4
            00:00:03,000 --> 00:00:04,000
            [iso : 100] [latitude: -8.847000] [longitude: 115.161000] [rel_alt: 30.0]

            5
            00:00:04,000 --> 00:00:05,000
            [iso : 100] [latitude: -8.847000] [longitude: 115.161000] [rel_alt: 30.0]
            """;

        var parser = new SrtTelemetryParser();
        var frames = parser.ParseContent(srt);
        var trajectory = TelemetryTrajectoryBuilder.Build(frames);

        Assert.True(trajectory.HasValidCoordinates);
        Assert.Equal(4, trajectory.Points.Count);
        Assert.NotNull(trajectory.HomePoint);
        Assert.Equal(-8.848000, trajectory.HomePoint!.Value.Latitude, 6);
        Assert.Equal(115.160000, trajectory.HomePoint!.Value.Longitude, 6);

        // First segment flies due East (~90 deg), second flies due North (~0 deg), final hover preserves ~0 deg
        Assert.InRange(trajectory.Points[0].HeadingDegrees, 88.0, 92.0);
        Assert.True(trajectory.Points[1].HeadingDegrees < 3.0 || trajectory.Points[1].HeadingDegrees > 357.0);
        Assert.True(trajectory.Points[3].HeadingDegrees < 3.0 || trajectory.Points[3].HeadingDegrees > 357.0);

        Assert.True(trajectory.TotalPathLengthMeters > 200.0);
        Assert.True(trajectory.SpanMeters > 140.0);
    }

    [Fact]
    public void Build_CameraOnlySrtWithoutGps_ReturnsEmptyTrajectory()
    {
        const string cameraOnlySrt = """
            1
            00:00:00,000 --> 00:00:01,000
            [iso : 200] [shutter : 1/100.0] [ev : 0]
            """;

        var frames = new SrtTelemetryParser().ParseContent(cameraOnlySrt);
        var trajectory = TelemetryTrajectoryBuilder.Build(frames);

        Assert.False(trajectory.HasValidCoordinates);
        Assert.Empty(trajectory.Points);
        Assert.Null(TelemetryTrajectoryBuilder.InterpolateAt(trajectory, TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public void InterpolateAt_MidSegmentPosition_InterpolatesCoordinatesAndAltitudeSmoothly()
    {
        const string srt = """
            1
            00:00:00,000 --> 00:00:01,000
            [latitude: -6.200000] [longitude: 106.800000] [rel_alt: 10.0]

            2
            00:00:02,000 --> 00:00:03,000
            [latitude: -6.198000] [longitude: 106.802000] [rel_alt: 30.0]
            """;

        var frames = new SrtTelemetryParser().ParseContent(srt);
        var trajectory = TelemetryTrajectoryBuilder.Build(frames);

        var midPose = TelemetryTrajectoryBuilder.InterpolateAt(trajectory, TimeSpan.FromSeconds(1.0));
        Assert.NotNull(midPose);
        Assert.Equal(-6.199000, midPose!.Value.Latitude, 5);
        Assert.Equal(106.801000, midPose.Value.Longitude, 5);
        Assert.Equal(20.0, midPose.Value.RelativeAltitudeMeters!.Value, 3);
        Assert.Equal(0, midPose.Value.ActivePointIndex);
        Assert.InRange(midPose.Value.HeadingDegrees, 40.0, 50.0); // Northeast (~45 deg)
    }

    [Fact]
    public void InterpolateAngleDegrees_WrapsShortestPathAcrossNorthZero()
    {
        double mid = TelemetryTrajectoryBuilder.InterpolateAngleDegrees(354.0, 6.0, 0.5);
        Assert.True(mid < 0.01 || mid > 359.99);

        double reverseMid = TelemetryTrajectoryBuilder.InterpolateAngleDegrees(4.0, 356.0, 0.5);
        Assert.True(reverseMid < 0.01 || reverseMid > 359.99);
    }

    [Fact]
    public void WebMercatorAndZoomMath_RoundTripsAndPinsCursorCoordinateDuringZoom()
    {
        double lat = -8.650000;
        double lon = 115.216667;

        var (nx, ny) = TelemetryTrajectoryBuilder.LatLonToNormalizedMercator(lat, lon);
        var (rtLat, rtLon) = TelemetryTrajectoryBuilder.NormalizedMercatorToLatLon(nx, ny);
        Assert.Equal(lat, rtLat, 6);
        Assert.Equal(lon, rtLon, 6);

        double vw = 340.0;
        double vh = 248.0;
        double oldZoom = 16.0;
        double newZoom = 17.5;
        double cursorX = 92.0;
        double cursorY = 184.0;

        // Find geographic point initially at (cursorX, cursorY)
        double oldWorldPx = 256.0 * Math.Pow(2.0, oldZoom);
        var (targetLat, targetLon) = TelemetryTrajectoryBuilder.NormalizedMercatorToLatLon(
            nx + ((cursorX - (vw * 0.5)) / oldWorldPx),
            ny + ((cursorY - (vh * 0.5)) / oldWorldPx));

        var (newCenterLat, newCenterLon) = TelemetryTrajectoryBuilder.ComputeCursorAnchoredCenter(
            lat, lon, oldZoom, newZoom, cursorX, cursorY, vw, vh);

        var (projectedX, projectedY) = TelemetryTrajectoryBuilder.ProjectToViewport(
            targetLat, targetLon, newCenterLat, newCenterLon, newZoom, vw, vh);

        Assert.Equal(cursorX, projectedX, 3);
        Assert.Equal(cursorY, projectedY, 3);
    }

    [Fact]
    public void ComputeAutoFitZoom_ExpandedViewportYieldsHigherZoomThanCompactViewport()
    {
        const string srt = """
            1
            00:00:00,000 --> 00:00:01,000
            [latitude: -3.005000] [longitude: 106.739000] [rel_alt: 15.0]

            2
            00:00:10,000 --> 00:00:11,000
            [latitude: -3.002500] [longitude: 106.742500] [rel_alt: 45.0]
            """;

        var trajectory = TelemetryTrajectoryBuilder.Build(new SrtTelemetryParser().ParseContent(srt));
        double compactZoom = TelemetryTrajectoryBuilder.ComputeAutoFitZoom(trajectory, 200, 148, paddingPx: 24);
        double expandedZoom = TelemetryTrajectoryBuilder.ComputeAutoFitZoom(trajectory, 340, 248, paddingPx: 34);

        Assert.True(expandedZoom > compactZoom);

        var (barW, label) = TelemetryTrajectoryBuilder.ComputeNiceScaleBar(trajectory.CenterLatitude, expandedZoom);
        Assert.InRange(barW, 18.0, 74.0);
        Assert.False(string.IsNullOrWhiteSpace(label));
    }
}
