using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class SrtTelemetryParserTests
{
    [Fact]
    public void ParseContent_ModernDjiMini4HtmlFormat_ExtractsGpsAltitudeCameraAndSpeed()
    {
        const string sampleSrt = """
            1
            00:00:00,000 --> 00:00:01,000
            <font size="28">SrtCnt : 1, DiffTime : 16ms
            2026-11-28 16:42:10.120
            [iso : 100] [shutter : 1/120.0] [fnum : 170] [ev : -0.3] [focal_len : 24.00] [latitude: -8.848100] [longitude: 115.160200] [rel_alt: 42.500 abs_alt: 98.200]</font>

            2
            00:00:01,000 --> 00:00:02,000
            <font size="28">SrtCnt : 2, DiffTime : 16ms
            2026-11-28 16:42:11.120
            [iso : 100] [shutter : 1/240.0] [fnum : 170] [ev : 0] [focal_len : 24.00] [latitude: -8.848000] [longitude: 115.160200] [rel_alt: 45.800 abs_alt: 101.500]</font>
            """;

        var parser = new SrtTelemetryParser();
        var frames = parser.ParseContent(sampleSrt);

        Assert.Equal(2, frames.Count);

        var f1 = frames[0];
        Assert.Equal(100, f1.Iso);
        Assert.Equal("1/120.0", f1.Shutter);
        Assert.Equal(1.7, f1.FNumber);
        Assert.Equal(-0.3, f1.Ev);
        Assert.Equal(-8.8481, f1.Latitude!.Value, 4);
        Assert.Equal(115.1602, f1.Longitude!.Value, 4);
        Assert.Equal(42.5, f1.RelativeAltitudeMeters);
        Assert.Equal(0.0, f1.DistanceMeters);

        var f2 = SrtTelemetryParser.FindFrameAt(frames, TimeSpan.FromMilliseconds(1500));
        Assert.NotNull(f2);
        Assert.Equal(45.8, f2!.RelativeAltitudeMeters);
        Assert.True(f2.DistanceMeters > 10.0);
        Assert.True(f2.SpeedMps > 10.0);
        Assert.Equal(3.3, f2.VerticalSpeedMps);
    }

    [Fact]
    public void ParseContent_LegacyDjiMavicFormat_HandlesLonLatOrderAndHsVsCorrectly()
    {
        const string legacySrt = """
            1
            00:00:00,000 --> 00:00:01,000
            F/2.8, SS 500, ISO 200, EV 0, GPS (115.1602, -8.8481, 64), D 120.4m, H 64.0m, H.S 8.5m/s, V.S 1.2m/s
            """;

        var parser = new SrtTelemetryParser();
        var frames = parser.ParseContent(legacySrt);

        var f = Assert.Single(frames);
        Assert.Equal(200, f.Iso);
        Assert.Equal(2.8, f.FNumber);
        Assert.Equal(-8.8481, f.Latitude!.Value, 4);
        Assert.Equal(115.1602, f.Longitude!.Value, 4);
        Assert.Equal(64.0, f.RelativeAltitudeMeters);
        Assert.Equal(120.4, f.DistanceMeters);
        Assert.Equal(8.5, f.SpeedMps);
        Assert.Equal(1.2, f.VerticalSpeedMps);
    }

    [Fact]
    public void ParseContent_LegacyDotFormatWithDsAndHs_MapsHorizontalDsAndVerticalHs()
    {
        const string srt = """
            1
            00:00:00,000 --> 00:00:01,000
            F/2.8, SS 500, ISO 200, EV 0, GPS (115.1602, -8.8481, 64), D 120.4m, H 64.0m, D.S 8.5m/s, H.S 1.5m/s
            """;

        var parser = new SrtTelemetryParser();
        var frames = parser.ParseContent(srt);

        var f = Assert.Single(frames);
        Assert.Equal(8.5, f.SpeedMps);
        Assert.Equal(1.5, f.VerticalSpeedMps);
    }

    [Fact]
    public void ParseContent_PotensicAtomAssFormat_ExtractsDsHorizontalAndHsVerticalSpeeds()
    {
        const string atomSrt = """
            1
            00:00:02,666 --> 00:00:03,199
            {\a2\fs8}F1.8 SS:1/2000 ISO: 114 EV:0.0 H:6.3m D:5.1m HS:3.6km/h DS:7.2km/h GPS:(106.739120,-3.005152) ZOOM:1.00X
            """;

        var parser = new SrtTelemetryParser();
        var frames = parser.ParseContent(atomSrt);

        var f = Assert.Single(frames);
        Assert.Equal(1.8, f.FNumber);
        Assert.Equal("1/2000", f.Shutter);
        Assert.Equal(114, f.Iso);
        Assert.Equal(6.3, f.RelativeAltitudeMeters);
        Assert.Equal(5.1, f.DistanceMeters);
        Assert.Equal(2.0, f.SpeedMps); // DS: 7.2 km/h == 2.0 m/s horizontal speed
        Assert.Equal(1.0, f.VerticalSpeedMps); // HS: 3.6 km/h == 1.0 m/s vertical speed
        Assert.Equal(-3.005152, f.Latitude!.Value, 5);
        Assert.Equal(106.739120, f.Longitude!.Value, 5);
    }

    [Fact]
    public void ParseContent_PotensicAtomMpsFormat_ExtractsZeroHsAndNonZeroDs()
    {
        const string realAtomSrt = """
            1
            00:00:02,132 --> 00:00:02,665
            {\a2\fs8}F1.8 SS:1/50 ISO: 112 EV:0.0 H:1.7m D:24m HS:0.0m/s DS:0.3m/s GPS:(106.163155,-1.869957) ZOOM:1.00X
            """;

        var parser = new SrtTelemetryParser();
        var frames = parser.ParseContent(realAtomSrt);

        var f = Assert.Single(frames);
        Assert.Equal(0.3, f.SpeedMps);
        Assert.Equal(0.0, f.VerticalSpeedMps);
        Assert.Equal(-1.869957, f.Latitude!.Value, 6);
        Assert.Equal(106.163155, f.Longitude!.Value, 6);
    }

    [Fact]
    public void TryExtractRepresentativeGpsFromContent_SkipsZeroCoordinatesAndReturnsFirstValidFix()
    {
        const string srtWithZeroPrefix = """
            1
            00:00:00,000 --> 00:00:00,533
            {\a2\fs8}F1.8 SS:1/50 ISO: 112 EV:0 H:0.0m D:0m HS:0.0m/s DS:0.0m/s GPS:(0.000000,0.000000)

            2
            00:00:00,533 --> 00:00:01,066
            {\a2\fs8}F1.8 SS:1/50 ISO: 112 EV:0 H:1.7m D:24m HS:0.0m/s DS:0.3m/s GPS:(106.163147,-1.869958)
            """;

        var parser = new SrtTelemetryParser();
        var gps = parser.TryExtractRepresentativeGpsFromContent(srtWithZeroPrefix);

        Assert.NotNull(gps);
        Assert.Equal(-1.869958, gps!.Value.Latitude, 6);
        Assert.Equal(106.163147, gps.Value.Longitude, 6);
    }
}
