using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class FlightMapEngineTests
{
    [Fact]
    public void FilterMappedItems_FiltersByGpsValiditySourceAndSearchQuery()
    {
        var cloudOnly = new UnifiedFootageItem
        {
            UniqueKey = "c1",
            FileName = "DJI_0010.MP4",
            MediaType = FootageMediaType.Video,
            CaptureTimeLocal = new DateTime(2026, 11, 20, 9, 0, 0),
            CloudFileId = "drive_10",
            CloudHasCompanionSrt = true,
            SyncStatus = FootageSyncStatus.CloudOnly,
            Latitude = -8.8481,
            Longitude = 115.1602,
            LocationName = "Kuta Selatan, Badung, Bali"
        };

        var localOnly = new UnifiedFootageItem
        {
            UniqueKey = "l1",
            FileName = "PTSC_0020.MP4",
            MediaType = FootageMediaType.Video,
            CaptureTimeLocal = new DateTime(2026, 11, 21, 10, 0, 0),
            LocalFilePath = @"F:\DCIM\PTSC_0020.MP4",
            LocalSrtPath = @"F:\DCIM\PTSC_0020.SRT",
            SyncStatus = FootageSyncStatus.LocalOnly,
            Latitude = -1.8699,
            Longitude = 106.1631,
            LocationName = "Sungailiat, Bangka, Kepulauan Bangka Belitung"
        };

        var syncedBoth = new UnifiedFootageItem
        {
            UniqueKey = "b1",
            FileName = "DJI_0030.MP4",
            MediaType = FootageMediaType.Video,
            CaptureTimeLocal = new DateTime(2026, 11, 22, 16, 30, 0),
            LocalFilePath = @"F:\DCIM\DJI_0030.MP4",
            LocalSrtPath = @"F:\DCIM\DJI_0030.SRT",
            CloudFileId = "drive_30",
            CloudHasCompanionSrt = true,
            SyncStatus = FootageSyncStatus.SyncedBoth,
            Latitude = -6.2088,
            Longitude = 106.8456,
            LocationName = "Jakarta Pusat, DKI Jakarta"
        };

        var noGps = new UnifiedFootageItem
        {
            UniqueKey = "n1",
            FileName = "DJI_0099.JPG",
            MediaType = FootageMediaType.Photo,
            CaptureTimeLocal = new DateTime(2026, 11, 23, 8, 0, 0),
            LocalFilePath = @"F:\DCIM\DJI_0099.JPG",
            Latitude = 0.0,
            Longitude = 0.0
        };

        var catalog = new[] { cloudOnly, localOnly, syncedBoth, noGps };

        var all = FlightMapEngine.FilterMappedItems(catalog, FlightMapSourceFilter.All);
        Assert.Equal(3, all.Count);
        Assert.Equal("b1", all[0].UniqueKey); // Most recent first

        var cloud = FlightMapEngine.FilterMappedItems(catalog, FlightMapSourceFilter.Cloud);
        Assert.Equal(2, cloud.Count);
        Assert.Contains(cloud, i => i.UniqueKey == "c1");
        Assert.Contains(cloud, i => i.UniqueKey == "b1");

        var sd = FlightMapEngine.FilterMappedItems(catalog, FlightMapSourceFilter.MemoryCard);
        Assert.Equal(2, sd.Count);
        Assert.Contains(sd, i => i.UniqueKey == "l1");
        Assert.Contains(sd, i => i.UniqueKey == "b1");

        var searchBali = FlightMapEngine.FilterMappedItems(catalog, FlightMapSourceFilter.All, "Badung");
        var onlyBali = Assert.Single(searchBali);
        Assert.Equal("c1", onlyBali.UniqueKey);
    }

    [Fact]
    public void BuildScreenClusters_MergesNearbyAtLowZoomAndSeparatesAtHighZoom()
    {
        var clipA = new UnifiedFootageItem
        {
            UniqueKey = "a",
            FileName = "DJI_0001.MP4",
            CaptureTimeLocal = new DateTime(2026, 11, 20, 9, 0, 0),
            LocalFilePath = @"F:\DJI_0001.MP4",
            LocalSrtPath = @"F:\DJI_0001.SRT",
            Latitude = -8.848000,
            Longitude = 115.160000
        };
        var clipB = new UnifiedFootageItem
        {
            UniqueKey = "b",
            FileName = "DJI_0002.MP4",
            CaptureTimeLocal = new DateTime(2026, 11, 20, 9, 15, 0),
            CloudFileId = "drive_b",
            CloudHasCompanionSrt = true,
            Latitude = -8.847400,
            Longitude = 115.160800
        };

        var items = new[] { clipA, clipB };

        // At low zoom (z=10), ~110m apart projects to < 2px -> merges into 1 mixed cluster
        var zoomedOutNodes = FlightMapEngine.BuildScreenClusters(items, -8.8477, 115.1604, zoom: 10.0, viewportWidth: 1200, viewportHeight: 800);
        var cluster = Assert.Single(zoomedOutNodes);
        Assert.True(cluster.IsCluster);
        Assert.Equal(2, cluster.Count);
        Assert.True(cluster.CanZoomToSeparate);
        Assert.Equal(FlightNodeSourceCategory.Mixed, cluster.SourceCategory);

        // At high zoom (z=18), ~110m apart projects to > 100px -> separates into 2 exact first-point pins
        var zoomedInNodes = FlightMapEngine.BuildScreenClusters(items, -8.8477, 115.1604, zoom: 18.0, viewportWidth: 1200, viewportHeight: 800);
        Assert.Equal(2, zoomedInNodes.Count);
        Assert.All(zoomedInNodes, n => Assert.False(n.IsCluster));

        var pinA = Assert.Single(zoomedInNodes, n => n.PrimaryItem.UniqueKey == "a");
        Assert.Equal(clipA.Latitude!.Value, pinA.AnchorLatitude, 6);
        Assert.Equal(clipA.Longitude!.Value, pinA.AnchorLongitude, 6);
        Assert.Equal(FlightNodeSourceCategory.MemoryCardOnly, pinA.SourceCategory);
    }

    [Fact]
    public void SampleAnimatedTrajectory_AdvancesSmoothlyByCumulativeDistanceWithAccurateTipPose()
    {
        const string srt = """
            1
            00:00:00,000 --> 00:00:01,000
            [latitude: -8.848000] [longitude: 115.160000] [rel_alt: 10.0]

            2
            00:00:01,000 --> 00:00:02,000
            [latitude: -8.848000] [longitude: 115.162000] [rel_alt: 40.0]

            3
            00:00:02,000 --> 00:00:03,000
            [latitude: -8.846000] [longitude: 115.162000] [rel_alt: 70.0]
            """;

        var frames = new SrtTelemetryParser().ParseContent(srt);
        var traj = TelemetryTrajectoryBuilder.Build(frames);

        var startSample = FlightMapEngine.SampleAnimatedTrajectory(traj, 0.0);
        Assert.NotNull(startSample);
        Assert.Equal(-8.848000, startSample!.TipLatitude, 6);
        Assert.Equal(115.160000, startSample.TipLongitude, 6);
        Assert.False(startSample.IsComplete);

        var midSample = FlightMapEngine.SampleAnimatedTrajectory(traj, 0.35);
        Assert.NotNull(midSample);
        Assert.True(midSample!.RevealedPoints.Count >= 2);
        Assert.True(midSample.RevealedDistanceMeters > 0.0);
        Assert.True(midSample.RevealedDistanceMeters < traj.TotalPathLengthMeters);
        Assert.False(midSample.IsComplete);

        var endSample = FlightMapEngine.SampleAnimatedTrajectory(traj, 1.0);
        Assert.NotNull(endSample);
        Assert.True(endSample!.IsComplete);
        Assert.Equal(-8.846000, endSample.TipLatitude, 6);
        Assert.Equal(115.162000, endSample.TipLongitude, 6);
        Assert.Equal(traj.TotalPathLengthMeters, endSample.RevealedDistanceMeters, 2);

        double? maxAlt = FlightMapEngine.ComputeMaxRelativeAltitude(traj);
        Assert.Equal(70.0, maxAlt!.Value, 2);

        double durationMs = FlightMapEngine.ComputeFlightRevealDurationMs(traj);
        Assert.InRange(durationMs, 850.0, 1850.0);
    }

    [Fact]
    public void SimplifyTrajectoryForRendering_PreservesEndpointsAndCapsPointCount()
    {
        var frames = new List<TelemetryFrame>(2000);
        for (int i = 0; i < 2000; i++)
        {
            frames.Add(new TelemetryFrame
            {
                Index = i + 1,
                StartTime = TimeSpan.FromMilliseconds(i * 100),
                EndTime = TimeSpan.FromMilliseconds((i + 1) * 100),
                Latitude = -8.848000 + (i * 0.000005),
                Longitude = 115.160000 + (Math.Sin(i * 0.02) * 0.0005),
                RelativeAltitudeMeters = 25.0 + (i * 0.01)
            });
        }

        var full = TelemetryTrajectoryBuilder.Build(frames);
        Assert.Equal(2000, full.Points.Count);

        var simplified = FlightMapEngine.SimplifyTrajectoryForRendering(full, maxPoints: 300);
        Assert.True(simplified.HasValidCoordinates);
        Assert.InRange(simplified.Points.Count, 20, 300);
        Assert.Equal(full.Points[0].Latitude, simplified.Points[0].Latitude, 6);
        Assert.Equal(full.Points[0].Longitude, simplified.Points[0].Longitude, 6);
        Assert.Equal(full.Points[^1].Latitude, simplified.Points[^1].Latitude, 6);
        Assert.Equal(full.Points[^1].Longitude, simplified.Points[^1].Longitude, 6);
    }

    [Fact]
    public void ComputePopoverPlacement_FlipsToLeftNearRightEdgeAndClampsInsideViewport()
    {
        var rightRoom = FlightMapEngine.ComputePopoverPlacement(
            anchorX: 240, anchorY: 360, cardWidth: 334, cardHeight: 340,
            viewportWidth: 1200, viewportHeight: 800);
        Assert.False(rightRoom.PlacedOnLeft);
        Assert.True(rightRoom.Left > 240);
        Assert.InRange(rightRoom.Top, 72.0, 800 - 340 - 58.0);

        var nearRightEdge = FlightMapEngine.ComputePopoverPlacement(
            anchorX: 1120, anchorY: 760, cardWidth: 334, cardHeight: 340,
            viewportWidth: 1200, viewportHeight: 800);
        Assert.True(nearRightEdge.PlacedOnLeft);
        Assert.True(nearRightEdge.Left + 334 <= 1120);
        Assert.True(nearRightEdge.Top + 340 <= 800 - 58.0 + 0.01);
    }

    [Fact]
    public void ComputeBoundsFit_HandlesMultipleIslandsAndSinglePointCleanly()
    {
        var single = FlightMapEngine.ComputeBoundsFit([(-8.848, 115.160)], 1200, 800);
        Assert.Equal(-8.848, single.CenterLatitude, 4);
        Assert.Equal(115.160, single.CenterLongitude, 4);
        Assert.InRange(single.Zoom, 14.0, 17.6);

        var multi = FlightMapEngine.ComputeBoundsFit([(-8.848, 115.160), (-1.869, 106.163)], 1200, 800);
        Assert.True(multi.Zoom < single.Zoom);
        Assert.InRange(multi.Zoom, FlightMapEngine.FlightMapMinZoom, 10.0);

        var idLoc = new LocalizationService { LanguageCode = "id-ID" };
        var enLoc = new LocalizationService { LanguageCode = "en-US" };
        Assert.Equal("Peta Penerbangan", idLoc.NavFlightMap);
        Assert.Equal("Flight Map", enLoc.NavFlightMap);
    }
}
