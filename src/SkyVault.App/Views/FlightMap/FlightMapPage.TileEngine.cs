using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SkyVault.App.Services;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Windows.Foundation;
using Windows.UI;

namespace SkyVault.App.Views;

public sealed partial class FlightMapPage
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

    // =========================================================================
    // Viewport Sizing, Tactical Grid & Bounded Slippy Tile Engine
    // =========================================================================

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = e.NewSize.Width;
        double h = e.NewSize.Height;
        if (w <= 4 || h <= 4) return;

        MapViewportGrid.Clip = new RectangleGeometry { Rect = new Rect(0, 0, w, h) };
        DrawTacticalGrid(w, h);

        if (!_hasInitialCameraFit && _filteredMappedItems.Count > 0)
        {
            _hasInitialCameraFit = true;
            FitAllMappedFlights(animate: false);
            UpdateStatsAndEmptyState();
            return;
        }

        RebuildClustersAndMarkers(forceRebuild: false);
        RefreshMapVisuals(fetchNewTiles: true);
    }

    private void DrawTacticalGrid(double w, double h)
    {
        TacticalGridCanvas.Children.Clear();
        const double Step = 46.0;
        bool isLight = ActualTheme == ElementTheme.Light;
        TileCanvas.Opacity = isLight ? 0.98 : 0.90;

        var gridBrush = new SolidColorBrush(
            isLight
                ? Color.FromArgb(0x24, 0x02, 0x84, 0xC7)
                : Color.FromArgb(0x16, 0x38, 0xBD, 0xF8));

        for (double x = Step; x < w; x += Step)
        {
            TacticalGridCanvas.Children.Add(new Line
            {
                X1 = x,
                Y1 = 0,
                X2 = x,
                Y2 = h,
                Stroke = gridBrush,
                StrokeThickness = 1
            });
        }

        for (double y = Step; y < h; y += Step)
        {
            TacticalGridCanvas.Children.Add(new Line
            {
                X1 = 0,
                Y1 = y,
                X2 = w,
                Y2 = y,
                Stroke = gridBrush,
                StrokeThickness = 1
            });
        }
    }

    private void RefreshMapVisuals(bool fetchNewTiles)
    {
        var (vw, vh) = GetEffectiveViewportSize();
        if (vw <= 4 || vh <= 4) return;

        RepositionMarkerVisuals(vw, vh);
        MarkAllTrajectoriesDirty();
        RenderCurrentTrajectories(vw, vh, forceCameraRedraw: true);

        if (_activeNode is not null && FlightPreviewCard.Visibility == Visibility.Visible)
        {
            if (_isCardManuallyPositioned)
            {
                ClampPreviewCardInsideViewport();
            }
            else if (!_isCameraAnimating)
            {
                PositionPreviewCardForNode(_activeNode, animateGlide: !_isPointerPressed);
            }
        }

        var (barW, barLabel) = TelemetryTrajectoryBuilder.ComputeNiceScaleBar(_centerLat, _zoom, maxBarWidthPx: 72.0);
        ScaleBarLine.Width = barW;
        ScaleBarText.Text = barLabel;

        UpdateSlippyTiles(vw, vh, fetchMissingTiles: fetchNewTiles);
    }

    private void UpdateSlippyTiles(double vw, double vh, bool fetchMissingTiles)
    {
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
                    if (!fetchMissingTiles)
                    {
                        continue;
                    }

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

        // Reposition visible tiles and strictly prune off-screen & stale fallback tiles across ALL zoom levels
        long nowTick = Environment.TickCount64;
        var keysToRemove = new List<string>();
        var retainedNonTarget = new List<(string Key, double DistSq)>();

        foreach (var kv in _tileVisuals)
        {
            var entry = kv.Value;
            if (entry.Style != _mapStyle)
            {
                keysToRemove.Add(kv.Key);
                continue;
            }

            bool isTargetZoom = entry.Z == targetZ;

            // Keep failed target tiles as zero-visual tombstones while on-screen during cooldown to guarantee zero re-fetch loops
            if (entry.IsFailed)
            {
                if (!isTargetZoom || !neededTargetKeys.Contains(kv.Key) || (nowTick - entry.FailedAtTick) >= 20_000)
                {
                    keysToRemove.Add(kv.Key);
                }
                continue;
            }

            int zoomDiff = Math.Abs(entry.Z - targetZ);

            // Never keep un-loaded fallback tiles or fallback tiles >1 zoom level away (prevents huge stretched GPU surfaces)
            if (!isTargetZoom && (allTargetTilesReady || !entry.IsLoaded || zoomDiff > 1))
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

            // Prune ANY off-screen tile (target OR fallback) so Canvas & WIC/D2D surfaces stay strictly bounded
            double pad = isTargetZoom ? tileSizePx * 0.35 : 8.0;
            bool isOffscreen = (px + tileSizePx < -pad) || (px > vw + pad) ||
                               (py + tileSizePx < -pad) || (py > vh + pad);

            if (isOffscreen && (!isTargetZoom || !neededTargetKeys.Contains(kv.Key)))
            {
                keysToRemove.Add(kv.Key);
                continue;
            }

            if (entry.ImageElement is { } imgEl)
            {
                imgEl.Width = tileSizePx + 0.8;
                imgEl.Height = tileSizePx + 0.8;
                Canvas.SetLeft(imgEl, px);
                Canvas.SetTop(imgEl, py);
                Canvas.SetZIndex(imgEl, isTargetZoom ? 2 : 1);
            }

            if (!isTargetZoom)
            {
                double cx = px + (tileSizePx * 0.5) - (vw * 0.5);
                double cy = py + (tileSizePx * 0.5) - (vh * 0.5);
                retainedNonTarget.Add((kv.Key, (cx * cx) + (cy * cy)));
            }
        }

        foreach (var remKey in keysToRemove)
        {
            RemoveTileVisual(remKey);
        }

        // Hard cap total active Image controls in TileCanvas to prevent GPU texture growth under any zoom/pan pattern
        if (_tileVisuals.Count > MaxActiveTileVisuals && retainedNonTarget.Count > 0)
        {
            int excess = _tileVisuals.Count - MaxActiveTileVisuals;
            foreach (var extra in retainedNonTarget.OrderByDescending(x => x.DistSq).Take(excess))
            {
                RemoveTileVisual(extra.Key);
            }
        }
    }

    private void RemoveTileVisual(string key)
    {
        if (_tileVisuals.Remove(key, out var removed))
        {
            ReleaseTileImageElement(removed);
        }
    }

    private void ReleaseTileImageElement(ActiveTileVisual entry)
    {
        if (entry.ImageElement is { } img)
        {
            img.Source = null;
            TileCanvas.Children.Remove(img);
            entry.ImageElement = null;
        }
    }

    private void QueueTileCleanupRefresh()
    {
        if (_tileRefreshQueued) return;
        _tileRefreshQueued = true;

        DispatcherQueue.TryEnqueue(() =>
        {
            _tileRefreshQueued = false;
            var (vw, vh) = GetEffectiveViewportSize();
            if (vw > 4 && vh > 4)
            {
                // Completion/failure callbacks ONLY prune stale fallback tiles; never spawn new fetches!
                UpdateSlippyTiles(vw, vh, fetchMissingTiles: false);
            }
        });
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
                    ReleaseTileImageElement(entry);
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
                    QueueTileCleanupRefresh();
                }
                else
                {
                    entry.IsFailed = true;
                    entry.FailedAtTick = Environment.TickCount64;
                    ReleaseTileImageElement(entry);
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
        _tileRefreshQueued = false;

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
