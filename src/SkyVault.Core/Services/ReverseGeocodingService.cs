using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using SkyVault.Core.Data;

namespace SkyVault.Core.Services;

/// <summary>
/// Resolves GPS coordinates from drone .SRT telemetry into concise administrative place names
/// (Daerah/Kecamatan, Kota/Kabupaten, Provinsi) using persistent ~1.1 km grid caching in SQLite
/// and rate-limited OpenStreetMap Nominatim with BigDataCloud fallback.
/// </summary>
public sealed class ReverseGeocodingService
{
    private const string UserAgentHeader = "SkyVault-DroneFootageSync/1.0 (Windows x64)";
    private const int MinNominatimIntervalMs = 1100;

    private readonly SkyVaultDatabase _database;
    private readonly HttpClient _http;
    private readonly bool _enforceRateLimit;
    private readonly ConcurrentDictionary<string, string> _memoryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _cacheInitLock = new(1, 1);
    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private bool _cacheLoaded;
    private long _lastNominatimTick;

    public ReverseGeocodingService(SkyVaultDatabase database, HttpMessageHandler? customHandler = null)
    {
        _database = database;
        _enforceRateLimit = customHandler is null;
        _http = customHandler is not null
            ? new HttpClient(customHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(15) }
            : CreateDefaultHttpClient();
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public static string BuildGridKey(double latitude, double longitude)
    {
        double rLat = Math.Round(latitude, 2, MidpointRounding.AwayFromZero);
        double rLon = Math.Round(longitude, 2, MidpointRounding.AwayFromZero);
        if (rLat == 0.0) rLat = 0.0;
        if (rLon == 0.0) rLon = 0.0;
        return string.Create(CultureInfo.InvariantCulture, $"{rLat:F2},{rLon:F2}");
    }

    public async Task EnsureCacheLoadedAsync()
    {
        if (_cacheLoaded) return;

        await _cacheInitLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_cacheLoaded) return;

            var persisted = await _database.LoadAllGeocodeCacheAsync().ConfigureAwait(false);
            foreach (var kv in persisted)
            {
                _memoryCache.TryAdd(kv.Key, kv.Value);
            }
            _cacheLoaded = true;
        }
        finally
        {
            _cacheInitLock.Release();
        }
    }

    public string? TryGetCachedLocation(double latitude, double longitude)
    {
        if (!IsValidCoordinate(latitude, longitude)) return null;
        string gridKey = BuildGridKey(latitude, longitude);
        return _memoryCache.TryGetValue(gridKey, out var location) ? location : null;
    }

    public async Task<string?> ResolveLocationAsync(double latitude, double longitude, CancellationToken ct = default)
    {
        if (!IsValidCoordinate(latitude, longitude)) return null;

        await EnsureCacheLoadedAsync().ConfigureAwait(false);

        string gridKey = BuildGridKey(latitude, longitude);
        if (_memoryCache.TryGetValue(gridKey, out var cached))
        {
            return cached;
        }

        await _requestLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_memoryCache.TryGetValue(gridKey, out cached))
            {
                return cached;
            }

            string latStr = latitude.ToString("0.######", CultureInfo.InvariantCulture);
            string lonStr = longitude.ToString("0.######", CultureInfo.InvariantCulture);

            string? resolved = await QueryNominatimAsync(latStr, lonStr, zoom: 14, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(resolved))
            {
                // Retry once at regional zoom=10 for offshore / coastal drone points
                resolved = await QueryNominatimAsync(latStr, lonStr, zoom: 10, ct).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(resolved))
            {
                resolved = await QueryBigDataCloudAsync(latStr, lonStr, ct).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(resolved))
            {
                _memoryCache[gridKey] = resolved;
                await _database.UpsertGeocodeCacheAsync(gridKey, latitude, longitude, resolved).ConfigureAwait(false);
            }

            return resolved;
        }
        finally
        {
            _requestLock.Release();
        }
    }

    private async Task<string?> QueryNominatimAsync(string latStr, string lonStr, int zoom, CancellationToken ct)
    {
        try
        {
            if (_enforceRateLimit)
            {
                long elapsed = Environment.TickCount64 - Volatile.Read(ref _lastNominatimTick);
                if (_lastNominatimTick > 0 && elapsed < MinNominatimIntervalMs)
                {
                    await Task.Delay((int)(MinNominatimIntervalMs - elapsed), ct).ConfigureAwait(false);
                }
            }

            string url = $"https://nominatim.openstreetmap.org/reverse?format=jsonv2&lat={latStr}&lon={lonStr}&zoom={zoom}&addressdetails=1&accept-language=id";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgentHeader);
            req.Headers.TryAddWithoutValidation("Accept-Language", "id,en;q=0.8");

            Volatile.Write(ref _lastNominatimTick, Environment.TickCount64);

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return FormatConciseLocationFromNominatimJson(json);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> QueryBigDataCloudAsync(string latStr, string lonStr, CancellationToken ct)
    {
        try
        {
            string url = $"https://api.bigdatacloud.net/data/reverse-geocode-client?latitude={latStr}&longitude={lonStr}&localityLanguage=id";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgentHeader);

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return FormatConciseLocationFromBigDataCloudJson(json);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public static string? FormatConciseLocationFromNominatimJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string? daerah = null;
            string? kota = null;
            string? provinsi = null;
            string? country = null;

            if (root.TryGetProperty("address", out var addr) && addr.ValueKind == JsonValueKind.Object)
            {
                daerah = FirstNonEmptyProperty(addr,
                    "suburb", "city_district", "district", "town", "municipality", "village", "hamlet", "neighbourhood");
                kota = FirstNonEmptyProperty(addr,
                    "city", "county", "regency", "state_district");
                provinsi = FirstNonEmptyProperty(addr,
                    "state", "province", "region");
                country = FirstNonEmptyProperty(addr, "country");
            }

            string? concise = BuildConciseAdministrativeName(daerah, kota, provinsi);
            if (!string.IsNullOrWhiteSpace(concise)) return concise;

            string? name = FirstNonEmptyProperty(root, "name");
            return BuildConciseAdministrativeName(name, null, country);
        }
        catch
        {
            return null;
        }
    }

    public static string? FormatConciseLocationFromBigDataCloudJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string? daerah = FirstNonEmptyProperty(root, "locality");
            string? kota = FirstNonEmptyProperty(root, "city");
            string? provinsi = FirstNonEmptyProperty(root, "principalSubdivision");
            string? country = FirstNonEmptyProperty(root, "countryName");

            string? concise = BuildConciseAdministrativeName(daerah, kota, provinsi);
            return !string.IsNullOrWhiteSpace(concise) ? concise : country;
        }
        catch
        {
            return null;
        }
    }

    public static string? BuildConciseAdministrativeName(string? daerah, string? kota, string? provinsi)
    {
        string? d = CleanPart(daerah);
        string? k = CleanPart(kota);
        string? p = NormalizeProvinceName(CleanPart(provinsi));

        if (d is not null && k is not null && IsAdminPrefixVariant(d, k, out string? preferredDk))
        {
            d = null;
            k = preferredDk;
        }

        if (k is not null && p is not null && IsAdminPrefixVariant(k, p, out string? preferredKp))
        {
            k = null;
            p = preferredKp;
        }

        var parts = new List<string>(3);
        AddDistinctPart(parts, d);
        AddDistinctPart(parts, k);
        AddDistinctPart(parts, p);

        return parts.Count > 0 ? string.Join(", ", parts) : null;
    }

    private static string? FirstNonEmptyProperty(JsonElement obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (obj.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String)
            {
                string? val = el.GetString();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    return val.Trim();
                }
            }
        }
        return null;
    }

    private static string? CleanPart(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Trim();
    }

    private static string? NormalizeProvinceName(string? province)
    {
        if (string.IsNullOrWhiteSpace(province)) return null;
        if (province.Equals("Daerah Khusus Ibukota Jakarta", StringComparison.OrdinalIgnoreCase))
            return "DKI Jakarta";
        if (province.Equals("Daerah Istimewa Yogyakarta", StringComparison.OrdinalIgnoreCase))
            return "DI Yogyakarta";
        return province;
    }

    private static bool IsAdminPrefixVariant(string a, string b, out string preferred)
    {
        if (a.Equals(b, StringComparison.OrdinalIgnoreCase))
        {
            preferred = b;
            return true;
        }

        string[] prefixes = ["Kota ", "Kabupaten ", "Kab. ", "Kecamatan ", "Kec. ", "City of "];
        foreach (var prefix in prefixes)
        {
            if (b.Equals(prefix + a, StringComparison.OrdinalIgnoreCase))
            {
                preferred = b;
                return true;
            }
            if (a.Equals(prefix + b, StringComparison.OrdinalIgnoreCase))
            {
                preferred = a;
                return true;
            }
        }

        preferred = b;
        return false;
    }

    private static void AddDistinctPart(List<string> parts, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return;
        if (!parts.Any(existing => existing.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
        {
            parts.Add(candidate);
        }
    }

    private static bool IsValidCoordinate(double lat, double lon) =>
        !double.IsNaN(lat) && !double.IsNaN(lon) &&
        Math.Abs(lat) <= 90.0 &&
        Math.Abs(lon) <= 180.0 &&
        (Math.Abs(lat) > 0.0001 || Math.Abs(lon) > 0.0001);
}
