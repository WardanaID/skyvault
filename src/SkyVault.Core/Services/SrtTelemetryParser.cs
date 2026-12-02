using System.Globalization;
using System.Text.RegularExpressions;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed partial class SrtTelemetryParser
{
    [GeneratedRegex(@"(?<start>\d{2}:\d{2}:\d{2}[,\.]\d{3})\s*-->\s*(?<end>\d{2}:\d{2}:\d{2}[,\.]\d{3})", RegexOptions.Compiled)]
    private static partial Regex TimecodeRegex();

    [GeneratedRegex(@"<[^>]+>|\{\\[^}]+\}", RegexOptions.Compiled)]
    private static partial Regex MarkupTagRegex();

    [GeneratedRegex(@"\[iso\s*:\s*(?<val>\d+)\]|ISO\s*:?\s*(?<val2>\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex IsoRegex();

    [GeneratedRegex(@"\[shutter\s*:\s*(?<val>[^\]]+)\]|SS\s*:?\s*(?<val2>[0-9./]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex ShutterRegex();

    [GeneratedRegex(@"\[fnum\s*:\s*(?<val>[0-9.]+)\]|(?:^|\s)F/?(?<val2>[0-9]+\.[0-9]+|[1-9][0-9]*)", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex FNumRegex();

    [GeneratedRegex(@"\[ev\s*:\s*(?<val>[-+0-9.]+)\]|EV\s*:?\s*(?<val2>[-+0-9.]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex EvRegex();

    [GeneratedRegex(@"\[focal_len\s*:\s*(?<val>[0-9.]+)\]", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex FocalRegex();

    [GeneratedRegex(@"\[latitude\s*:\s*(?<val>[-+0-9.]+)\]", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex LatBracketRegex();

    [GeneratedRegex(@"\[longitude\s*:\s*(?<val>[-+0-9.]+)\]", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex LonBracketRegex();

    [GeneratedRegex(@"GPS\s*:?\s*\(\s*(?<p1>[-+0-9.]+)\s*,\s*(?<p2>[-+0-9.]+)(?:\s*,\s*(?<p3>[-+0-9.]+)[Mm]?)?\s*\)", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex ParenGpsRegex();

    [GeneratedRegex(@"rel_alt\s*:\s*(?<rel>[-+0-9.]+)(?:\s+abs_alt\s*:\s*(?<abs>[-+0-9.]+))?", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex RelAltRegex();

    [GeneratedRegex(@"(?:^|\s|,)H\s*:?\s*(?<alt>[-+0-9.]+)\s*m\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex LegacyHeightRegex();

    [GeneratedRegex(@"(?:^|\s|,)D\s*:?\s*(?<dist>[0-9.]+)\s*m\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex LegacyDistRegex();

    [GeneratedRegex(@"(?:^|\s|,)D\.?S\s*:?\s*(?<spd>[-+0-9.]+)\s*(?<unit>km/h|m/s)", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex DistanceSpeedRegex();

    [GeneratedRegex(@"(?:^|\s|,)H\.?S\s*:?\s*(?<spd>[-+0-9.]+)\s*(?<unit>km/h|m/s)", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex HeightSpeedRegex();

    [GeneratedRegex(@"(?:^|\s|,)V\.?S\s*:?\s*(?<spd>[-+0-9.]+)\s*(?<unit>km/h|m/s)", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitVerticalSpeedRegex();

    public async Task<List<TelemetryFrame>> ParseFileAsync(string srtFilePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(srtFilePath) || !File.Exists(srtFilePath))
        {
            return [];
        }

        var content = await File.ReadAllTextAsync(srtFilePath, cancellationToken).ConfigureAwait(false);
        return ParseContent(content);
    }

    public List<TelemetryFrame> ParseContent(string srtContent)
    {
        var frames = new List<TelemetryFrame>();
        if (string.IsNullOrWhiteSpace(srtContent))
        {
            return frames;
        }

        var blocks = Regex.Split(srtContent.Replace("\r\n", "\n"), @"\n\s*\n");
        double? homeLat = null;
        double? homeLon = null;
        double? prevLat = null;
        double? prevLon = null;
        double? prevRelAlt = null;
        TimeSpan? prevTime = null;
        TimeSpan? prevAltTime = null;

        int frameIndex = 0;

        foreach (var rawBlock in blocks)
        {
            if (string.IsNullOrWhiteSpace(rawBlock)) continue;

            var tcMatch = TimecodeRegex().Match(rawBlock);
            if (!tcMatch.Success) continue;

            if (!TryParseSrtTime(tcMatch.Groups["start"].Value, out var startTime) ||
                !TryParseSrtTime(tcMatch.Groups["end"].Value, out var endTime))
            {
                continue;
            }

            string cleaned = MarkupTagRegex().Replace(rawBlock, " ");

            int? iso = TryInt(IsoRegex().Match(cleaned));
            string? shutter = TryStr(ShutterRegex().Match(cleaned));
            double? rawFnum = TryDouble(FNumRegex().Match(cleaned));
            double? fnum = rawFnum.HasValue
                ? (rawFnum.Value >= 25.0 ? Math.Round(rawFnum.Value / 100.0, 1) : rawFnum.Value)
                : null;
            double? ev = TryDouble(EvRegex().Match(cleaned));
            double? focal = TryDouble(FocalRegex().Match(cleaned));

            double? lat = TryDouble(LatBracketRegex().Match(cleaned));
            double? lon = TryDouble(LonBracketRegex().Match(cleaned));
            double? relAlt = null;
            double? absAlt = null;

            var altMatch = RelAltRegex().Match(cleaned);
            if (altMatch.Success)
            {
                relAlt = ParseNullableDouble(altMatch.Groups["rel"].Value);
                absAlt = ParseNullableDouble(altMatch.Groups["abs"].Value);
            }

            if (!lat.HasValue || !lon.HasValue)
            {
                var gpsMatch = ParenGpsRegex().Match(cleaned);
                if (gpsMatch.Success)
                {
                    var p1 = ParseNullableDouble(gpsMatch.Groups["p1"].Value);
                    var p2 = ParseNullableDouble(gpsMatch.Groups["p2"].Value);
                    if (p1.HasValue && p2.HasValue)
                    {
                        // Potensic ATOM & Legacy DJI Mavic output GPS:(Lon, Lat) where |Lon| > 90 in Indonesia (e.g. 106.73, -3.00)
                        if (Math.Abs(p1.Value) > 90.0 && Math.Abs(p2.Value) <= 90.0)
                        {
                            lon = p1;
                            lat = p2;
                        }
                        else
                        {
                            lat = p1;
                            lon = p2;
                        }
                    }

                    if (!relAlt.HasValue)
                    {
                        relAlt = ParseNullableDouble(gpsMatch.Groups["p3"].Value);
                    }
                }
            }

            if (!relAlt.HasValue)
            {
                var hMatch = LegacyHeightRegex().Match(cleaned);
                if (hMatch.Success) relAlt = ParseNullableDouble(hMatch.Groups["alt"].Value);
            }

            double? dist = null;
            var dMatch = LegacyDistRegex().Match(cleaned);
            if (dMatch.Success) dist = ParseNullableDouble(dMatch.Groups["dist"].Value);

            double? dsSpd = ParseSpeedMatchMps(DistanceSpeedRegex().Match(cleaned));
            double? hsSpd = ParseSpeedMatchMps(HeightSpeedRegex().Match(cleaned));
            double? vsSpd = ParseSpeedMatchMps(ExplicitVerticalSpeedRegex().Match(cleaned));

            double? horizSpeed;
            double? vertSpeed;
            if (vsSpd.HasValue)
            {
                horizSpeed = dsSpd ?? hsSpd;
                vertSpeed = vsSpd;
            }
            else
            {
                horizSpeed = dsSpd;
                vertSpeed = hsSpd;
            }

            if (relAlt.HasValue)
            {
                if (!vertSpeed.HasValue && prevRelAlt.HasValue && prevAltTime.HasValue)
                {
                    var dtAlt = (startTime - prevAltTime.Value).TotalSeconds;
                    if (dtAlt > 0.05)
                    {
                        vertSpeed = Math.Round((relAlt.Value - prevRelAlt.Value) / dtAlt, 1);
                    }
                }
                prevRelAlt = relAlt;
                prevAltTime = startTime;
            }

            bool validGps = lat.HasValue && lon.HasValue &&
                            (Math.Abs(lat.Value) > 0.00001 || Math.Abs(lon.Value) > 0.00001);

            if (validGps)
            {
                homeLat ??= lat;
                homeLon ??= lon;

                if (!dist.HasValue && homeLat.HasValue && homeLon.HasValue)
                {
                    dist = Math.Round(HaversineMeters(homeLat.Value, homeLon.Value, lat!.Value, lon!.Value), 1);
                }

                if (!horizSpeed.HasValue && prevLat.HasValue && prevLon.HasValue && prevTime.HasValue)
                {
                    var dtSec = (startTime - prevTime.Value).TotalSeconds;
                    if (dtSec > 0.05)
                    {
                        var stepMeters = HaversineMeters(prevLat.Value, prevLon.Value, lat!.Value, lon!.Value);
                        horizSpeed = Math.Round(stepMeters / dtSec, 1);
                    }
                }

                prevLat = lat;
                prevLon = lon;
                prevTime = startTime;
            }

            frames.Add(new TelemetryFrame
            {
                Index = ++frameIndex,
                StartTime = startTime,
                EndTime = endTime,
                Latitude = lat,
                Longitude = lon,
                RelativeAltitudeMeters = relAlt,
                AbsoluteAltitudeMeters = absAlt,
                DistanceMeters = dist,
                SpeedMps = horizSpeed,
                VerticalSpeedMps = vertSpeed,
                Iso = iso,
                Shutter = shutter,
                FNumber = fnum,
                Ev = ev,
                FocalLengthMm = focal
            });
        }

        return frames;
    }

    public (double Latitude, double Longitude)? TryExtractRepresentativeGpsFromFile(string? srtFilePath)
    {
        if (string.IsNullOrWhiteSpace(srtFilePath) || !File.Exists(srtFilePath))
        {
            return null;
        }

        try
        {
            return TryExtractRepresentativeGpsFromLines(File.ReadLines(srtFilePath).Take(600));
        }
        catch
        {
            return null;
        }
    }

    public (double Latitude, double Longitude)? TryExtractRepresentativeGpsFromContent(string? srtContent)
    {
        if (string.IsNullOrWhiteSpace(srtContent))
        {
            return null;
        }

        return TryExtractRepresentativeGpsFromLines(EnumerateLines(srtContent).Take(600));
    }

    private static (double Latitude, double Longitude)? TryExtractRepresentativeGpsFromLines(IEnumerable<string> lines)
    {
        double? pendingLat = null;
        double? pendingLon = null;

        foreach (var rawLine in lines)
        {
            if (string.IsNullOrWhiteSpace(rawLine))
            {
                pendingLat = null;
                pendingLon = null;
                continue;
            }

            string cleaned = MarkupTagRegex().Replace(rawLine, " ");

            double? lineLat = TryDouble(LatBracketRegex().Match(cleaned));
            double? lineLon = TryDouble(LonBracketRegex().Match(cleaned));
            if (lineLat.HasValue) pendingLat = lineLat;
            if (lineLon.HasValue) pendingLon = lineLon;

            if (pendingLat.HasValue && pendingLon.HasValue)
            {
                if (IsValidCoordinate(pendingLat.Value, pendingLon.Value))
                {
                    return (pendingLat.Value, pendingLon.Value);
                }
                pendingLat = null;
                pendingLon = null;
            }

            var gpsMatch = ParenGpsRegex().Match(cleaned);
            if (gpsMatch.Success)
            {
                var p1 = ParseNullableDouble(gpsMatch.Groups["p1"].Value);
                var p2 = ParseNullableDouble(gpsMatch.Groups["p2"].Value);
                if (p1.HasValue && p2.HasValue)
                {
                    (double lat, double lon) = Math.Abs(p1.Value) > 90.0 && Math.Abs(p2.Value) <= 90.0
                        ? (p2.Value, p1.Value)
                        : (p1.Value, p2.Value);

                    if (IsValidCoordinate(lat, lon))
                    {
                        return (lat, lon);
                    }
                }
            }
        }

        return null;
    }

    private static IEnumerable<string> EnumerateLines(string content)
    {
        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }

    private static bool IsValidCoordinate(double lat, double lon) =>
        Math.Abs(lat) <= 90.0 &&
        Math.Abs(lon) <= 180.0 &&
        (Math.Abs(lat) > 0.0001 || Math.Abs(lon) > 0.0001);

    private static double? ParseSpeedMatchMps(Match m)
    {
        if (!m.Success) return null;
        var rawSpd = ParseNullableDouble(m.Groups["spd"].Value);
        if (!rawSpd.HasValue) return null;

        bool isKmh = m.Groups["unit"].Value.Equals("km/h", StringComparison.OrdinalIgnoreCase);
        return isKmh ? Math.Round(rawSpd.Value / 3.6, 1) : rawSpd.Value;
    }

    public static TelemetryFrame? FindFrameAt(IReadOnlyList<TelemetryFrame> frames, TimeSpan position)
    {
        if (frames.Count == 0) return null;

        int low = 0;
        int high = frames.Count - 1;

        while (low <= high)
        {
            int mid = low + ((high - low) / 2);
            var frame = frames[mid];

            if (position < frame.StartTime)
            {
                high = mid - 1;
            }
            else if (position > frame.EndTime)
            {
                low = mid + 1;
            }
            else
            {
                return frame;
            }
        }

        int clamped = Math.Clamp(low, 0, frames.Count - 1);
        return frames[clamped];
    }

    private static bool TryParseSrtTime(string raw, out TimeSpan ts)
    {
        return TimeSpan.TryParseExact(
            raw.Replace(',', '.'),
            @"hh\:mm\:ss\.fff",
            CultureInfo.InvariantCulture,
            out ts);
    }

    private static int? TryInt(Match m)
    {
        if (!m.Success) return null;
        var s = m.Groups["val"].Success ? m.Groups["val"].Value : m.Groups["val2"].Value;
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private static string? TryStr(Match m)
    {
        if (!m.Success) return null;
        var s = (m.Groups["val"].Success ? m.Groups["val"].Value : m.Groups["val2"].Value).Trim();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static double? TryDouble(Match m)
    {
        if (!m.Success) return null;
        var s = m.Groups["val"].Success ? m.Groups["val"].Value : m.Groups["val2"].Value;
        return ParseNullableDouble(s);
    }

    private static double? ParseNullableDouble(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    private static double HaversineMeters(double lat1, double lon1, double lat2, double lon2)
    {
        const double EarthRadiusMeters = 6_371_000.0;
        double dLat = DegreesToRadians(lat2 - lat1);
        double dLon = DegreesToRadians(lon2 - lon1);
        double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                   Math.Cos(DegreesToRadians(lat1)) * Math.Cos(DegreesToRadians(lat2)) *
                   Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        double c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        return EarthRadiusMeters * c;
    }

    private static double DegreesToRadians(double deg) => deg * (Math.PI / 180.0);
}
