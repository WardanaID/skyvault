using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkyVault.App.Services;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Controls;

public sealed partial class TelemetryMiniMapControl
{
    private sealed class ActiveTileVisual
    {
        public required string Key { get; init; }
        public required TelemetryMapStyle Style { get; init; }
        public required int Z { get; init; }
        public required int X { get; init; }
        public required int Y { get; init; }
        public Image? ImageElement { get; set; }
        public bool IsLoaded { get; set; }
        public bool IsFailed { get; set; }
        public long FailedAtTick { get; set; }
    }

    private void UpdateSlippyTiles(bool fetchMissingTiles = true)
    {
        if (!_trajectory.HasValidCoordinates) return;

        var (vw, vh) = GetEffectiveViewportSize();
        if (vw <= 4 || vh <= 4) return;

        _tileSessionCts ??= new CancellationTokenSource();
        var ct = _tileSessionCts.Token;

        int maxNativeZ = MapTileCacheService.GetMaxNativeTileZoom(_mapStyle);
        int targetZ = Math.Clamp((int)Math.Floor(_zoom), 2, maxNativeZ);
        int tileCountAxis = 1 << targetZ;

        var (cnx, cny) = TelemetryTrajectoryBuilder.LatLonToNormalizedMercator(_centerLat, _centerLon);
        double worldPixels = 256.0 * Math.Pow(2.0, _zoom);

        double halfSpanNx = (vw * 0.5) / worldPixels;
        double halfSpanNy = (vh * 0.5) / worldPixels;

        int minTileX = (int)Math.Floor((cnx - halfSpanNx) * tileCountAxis);
        int maxTileX = (int)Math.Floor((cnx + halfSpanNx) * tileCountAxis);
        int minTileY = Math.Clamp((int)Math.Floor((cny - halfSpanNy) * tileCountAxis), 0, tileCountAxis - 1);
        int maxTileY = Math.Clamp((int)Math.Floor((cny + halfSpanNy) * tileCountAxis), 0, tileCountAxis - 1);

        var neededTargetKeys = new HashSet<string>(StringComparer.Ordinal);
        bool allTargetTilesReady = true;

        for (int ty = minTileY; ty <= maxTileY; ty++)
        {
            for (int tx = minTileX; tx <= maxTileX; tx++)
            {
                int wrappedX = ((tx % tileCountAxis) + tileCountAxis) % tileCountAxis;
                string instanceKey = $"{_mapStyle}:{targetZ}:{tx}:{ty}";
                neededTargetKeys.Add(instanceKey);

                if (!_tileVisuals.TryGetValue(instanceKey, out var entry))
                {
                    allTargetTilesReady = false;
                    if (!fetchMissingTiles) continue;

                    var img = new Image
                    {
                        Stretch = Stretch.Fill,
                        IsHitTestVisible = false
                    };
                    entry = new ActiveTileVisual
                    {
                        Key = instanceKey,
                        Style = _mapStyle,
                        Z = targetZ,
                        X = tx,
                        Y = ty,
                        ImageElement = img
                    };
                    _tileVisuals[instanceKey] = entry;
                    TileCanvas.Children.Add(img);
                    _ = LoadTileVisualAsync(entry, wrappedX, ct);
                }
                else if (!entry.IsLoaded)
                {
                    allTargetTilesReady = false;
                }
            }
        }

        // Position all currently tracked visuals and prune unneeded ones
        long nowTick = Environment.TickCount64;
        var keysToRemove = new List<string>();
        foreach (var kv in _tileVisuals)
        {
            var entry = kv.Value;
            if (entry.Style != _mapStyle)
            {
                keysToRemove.Add(kv.Key);
                continue;
            }

            bool isTargetZoom = entry.Z == targetZ;
            if (entry.IsFailed)
            {
                if (!isTargetZoom || !neededTargetKeys.Contains(kv.Key) || (nowTick - entry.FailedAtTick) >= 20_000)
                {
                    keysToRemove.Add(kv.Key);
                }
                continue;
            }

            if (!isTargetZoom && (allTargetTilesReady || !entry.IsLoaded || Math.Abs(entry.Z - targetZ) > 1))
            {
                keysToRemove.Add(kv.Key);
                continue;
            }

            double entryAxis = 1 << entry.Z;
            double tileNx0 = entry.X / entryAxis;
            double tileNy0 = entry.Y / entryAxis;
            double tileSizePx = worldPixels / entryAxis;

            double px = (vw * 0.5) + ((tileNx0 - cnx) * worldPixels);
            double py = (vh * 0.5) + ((tileNy0 - cny) * worldPixels);

            // Prune off-screen tiles of any zoom level
            if (!neededTargetKeys.Contains(kv.Key))
            {
                if (px + tileSizePx < -tileSizePx || px > vw + tileSizePx ||
                    py + tileSizePx < -tileSizePx || py > vh + tileSizePx)
                {
                    keysToRemove.Add(kv.Key);
                    continue;
                }
            }

            if (entry.ImageElement is { } imgEl)
            {
                imgEl.Width = tileSizePx + 0.75;
                imgEl.Height = tileSizePx + 0.75;
                Canvas.SetLeft(imgEl, px);
                Canvas.SetTop(imgEl, py);
                Canvas.SetZIndex(imgEl, isTargetZoom ? 2 : 1);
            }
        }

        foreach (var remKey in keysToRemove)
        {
            if (_tileVisuals.Remove(remKey, out var removed) && removed.ImageElement is { } img)
            {
                img.Source = null;
                TileCanvas.Children.Remove(img);
                removed.ImageElement = null;
            }
        }
    }

    private async Task LoadTileVisualAsync(ActiveTileVisual entry, int wrappedX, CancellationToken ct)
    {
        try
        {
            byte[]? bytes = await MapTileCacheService.Shared
                .GetTileBytesAsync(entry.Style, entry.Z, wrappedX, entry.Y, ct)
                .ConfigureAwait(false);

            if (ct.IsCancellationRequested) return;

            DispatcherQueue.TryEnqueue(async () =>
            {
                if (ct.IsCancellationRequested ||
                    !_tileVisuals.TryGetValue(entry.Key, out var current) ||
                    !ReferenceEquals(current, entry))
                {
                    return;
                }

                if (bytes is null)
                {
                    entry.IsFailed = true;
                    entry.FailedAtTick = Environment.TickCount64;
                    if (entry.ImageElement is { } failedImg)
                    {
                        failedImg.Source = null;
                        TileCanvas.Children.Remove(failedImg);
                        entry.ImageElement = null;
                    }
                    return;
                }

                var bmp = await MapTileCacheService.DecodeTileBitmapOnUiAsync(bytes);
                if (ct.IsCancellationRequested ||
                    !_tileVisuals.TryGetValue(entry.Key, out current) ||
                    !ReferenceEquals(current, entry))
                {
                    return;
                }

                if (bmp is not null && entry.ImageElement is { } imgEl)
                {
                    imgEl.Source = bmp;
                    entry.IsLoaded = true;
                    UpdateSlippyTiles(fetchMissingTiles: false);
                }
                else
                {
                    entry.IsFailed = true;
                    entry.FailedAtTick = Environment.TickCount64;
                    if (entry.ImageElement is { } badImg)
                    {
                        badImg.Source = null;
                        TileCanvas.Children.Remove(badImg);
                        entry.ImageElement = null;
                    }
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void ResetTileSession()
    {
        var prev = Interlocked.Exchange(ref _tileSessionCts, new CancellationTokenSource());
        prev?.Cancel();
        prev?.Dispose();
        foreach (var kv in _tileVisuals)
        {
            if (kv.Value.ImageElement is { } img)
            {
                img.Source = null;
                kv.Value.ImageElement = null;
            }
        }
        _tileVisuals.Clear();
        TileCanvas.Children.Clear();
    }
}
