using System.Globalization;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

/// <summary>
/// Pure geospatial clustering, camera framing, trajectory simplification, smooth animation sampling,
/// and smart popover layout engine for the Flight Map ("Peta Penerbangan") feature.
/// </summary>
public static partial class FlightMapEngine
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
}
