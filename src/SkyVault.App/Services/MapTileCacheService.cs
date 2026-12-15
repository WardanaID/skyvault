using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using SkyVault.Core.Services;
using Windows.Storage.Streams;

namespace SkyVault.App.Services;

public enum TelemetryMapStyle
{
    Satellite,
    Street
}

/// <summary>
/// Asynchronous Web Mercator slippy-map tile fetcher with two-tier caching (bounded RAM + persistent LocalAppData disk cache)
/// and graceful offline/failure cooldown so video playback never stalls when offline.
/// </summary>
public sealed class MapTileCacheService
{
    public static MapTileCacheService Shared { get; } = new();

    private const string UserAgentHeader = "SkyVault-DroneFootageSync/1.0 (Windows x64)";
    private const int MaxMemoryTiles = 180;
    private const long FailureCooldownMs = 20_000;

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _downloadLimiter = new(4, 4);
    private readonly string _diskCacheRoot;
    private readonly ConcurrentDictionary<string, byte[]> _memoryTiles = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _memoryOrder = new();
    private readonly ConcurrentDictionary<string, long> _recentFailures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<byte[]?>> _inflightDownloads = new(StringComparer.Ordinal);

    public MapTileCacheService()
    {
        _diskCacheRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkyVault",
            "Cache",
            "MapTiles");

        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(6),
            MaxConnectionsPerServer = 4
        };

        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
    }

    public static int GetMaxNativeTileZoom(TelemetryMapStyle style) => style switch
    {
        TelemetryMapStyle.Satellite => 17,
        TelemetryMapStyle.Street => 19,
        _ => 17
    };

    public static string BuildTileKey(TelemetryMapStyle style, int z, int x, int y) =>
        $"{(style == TelemetryMapStyle.Satellite ? "sat" : "osm")}_{z}_{x}_{y}";

    public async Task<byte[]?> GetTileBytesAsync(
        TelemetryMapStyle style,
        int z,
        int x,
        int y,
        CancellationToken ct = default)
    {
        int n = 1 << z;
        if (z < 0 || y < 0 || y >= n) return null;
        int wrappedX = ((x % n) + n) % n;

        string key = BuildTileKey(style, z, wrappedX, y);
        if (_memoryTiles.TryGetValue(key, out var cachedBytes))
        {
            return cachedBytes;
        }

        if (_recentFailures.TryGetValue(key, out long failedTick) &&
            (Environment.TickCount64 - failedTick) < FailureCooldownMs)
        {
            return null;
        }

        string diskPath = Path.Combine(_diskCacheRoot, $"{key}.tile");
        if (File.Exists(diskPath))
        {
            try
            {
                var info = new FileInfo(diskPath);
                if (info.Length >= 48 && (DateTime.UtcNow - info.LastWriteTimeUtc).TotalDays < 45)
                {
                    byte[] diskBytes = await File.ReadAllBytesAsync(diskPath, ct).ConfigureAwait(false);
                    if (FlightMapEngine.IsValidRasterTileBytes(diskBytes))
                    {
                        StoreInMemory(key, diskBytes);
                        return diskBytes;
                    }
                }
            }
            catch
            {
                // Proceed to network fetch if disk read encounters transient contention
            }
        }

        var sharedTask = _inflightDownloads.GetOrAdd(
            key,
            _ => FetchAndPersistTileCoreAsync(style, z, wrappedX, y, key, diskPath));

        try
        {
            return await sharedTask.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (sharedTask.IsCompleted)
            {
                _inflightDownloads.TryRemove(key, out _);
            }
        }
    }

    public static async Task<BitmapImage?> DecodeTileBitmapOnUiAsync(byte[]? bytes)
    {
        if (bytes is null || !FlightMapEngine.IsValidRasterTileBytes(bytes)) return null;

        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);

            var bitmap = new BitmapImage
            {
                DecodePixelWidth = 256,
                DecodePixelHeight = 256
            };
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private async Task<byte[]?> FetchAndPersistTileCoreAsync(
        TelemetryMapStyle style,
        int z,
        int x,
        int y,
        string key,
        string diskPath)
    {
        await _downloadLimiter.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_memoryTiles.TryGetValue(key, out var memHit))
            {
                return memHit;
            }

            string url = style == TelemetryMapStyle.Satellite
                ? $"https://server.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer/tile/{z}/{y}/{x}"
                : $"https://tile.openstreetmap.org/{z}/{x}/{y}.png";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgentHeader);
            req.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/apng,image/*,*/*;q=0.8");

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _recentFailures[key] = Environment.TickCount64;
                return null;
            }

            byte[] bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            if (!FlightMapEngine.IsValidRasterTileBytes(bytes))
            {
                _recentFailures[key] = Environment.TickCount64;
                return null;
            }

            StoreInMemory(key, bytes);
            _recentFailures.TryRemove(key, out _);

            _ = Task.Run(() =>
            {
                try
                {
                    Directory.CreateDirectory(_diskCacheRoot);
                    string tmp = $"{diskPath}.{Guid.NewGuid():N}.tmp";
                    File.WriteAllBytes(tmp, bytes);
                    File.Move(tmp, diskPath, overwrite: true);
                }
                catch
                {
                }
            });

            return bytes;
        }
        catch
        {
            _recentFailures[key] = Environment.TickCount64;
            return null;
        }
        finally
        {
            _downloadLimiter.Release();
        }
    }

    private void StoreInMemory(string key, byte[] bytes)
    {
        if (_memoryTiles.TryAdd(key, bytes))
        {
            _memoryOrder.Enqueue(key);
            while (_memoryTiles.Count > MaxMemoryTiles && _memoryOrder.TryDequeue(out var oldest))
            {
                _memoryTiles.TryRemove(oldest, out _);
            }
        }
    }
}
