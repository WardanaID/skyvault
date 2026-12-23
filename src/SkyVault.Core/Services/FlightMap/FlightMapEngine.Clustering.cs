using System.Security.Cryptography;
using System.Text;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public static partial class FlightMapEngine
{
    public const int ClusterPreviewInitialBatchSize = 12;
    public const int ClusterPreviewIncrementalBatchSize = 16;

    /// <summary>
    /// Orders cluster items for progressive preview rendering, guaranteeing that a requested
    /// <paramref name="spotlight"/> item is always visible in the initial batch without reordering
    /// when it already falls inside the initial batch.
    /// </summary>
    public static List<UnifiedFootageItem> OrderClusterItemsForProgressiveDisplay(
        IReadOnlyList<UnifiedFootageItem>? items,
        UnifiedFootageItem? spotlight,
        int initialBatchSize = ClusterPreviewInitialBatchSize)
    {
        if (items is null || items.Count == 0)
        {
            return [];
        }

        int safeInitial = Math.Max(1, initialBatchSize);
        var ordered = new List<UnifiedFootageItem>(items.Count);

        int spotlightIdx = -1;
        if (spotlight is not null)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (string.Equals(items[i].UniqueKey, spotlight.UniqueKey, StringComparison.Ordinal))
                {
                    spotlightIdx = i;
                    break;
                }
            }
        }

        if (spotlightIdx >= safeInitial)
        {
            ordered.Add(items[spotlightIdx]);
            for (int i = 0; i < items.Count; i++)
            {
                if (i != spotlightIdx)
                {
                    ordered.Add(items[i]);
                }
            }
        }
        else
        {
            for (int i = 0; i < items.Count; i++)
            {
                ordered.Add(items[i]);
            }
        }

        return ordered;
    }

    /// <summary>
    /// Computes the next exclusive item index to render for progressive scroll-triggered cluster loading.
    /// </summary>
    public static int ComputeNextClusterBatchEndIndex(
        int currentRenderedCount,
        int totalCount,
        int initialBatchSize = ClusterPreviewInitialBatchSize,
        int incrementalBatchSize = ClusterPreviewIncrementalBatchSize)
    {
        if (totalCount <= 0)
        {
            return 0;
        }

        int safeCurrent = Math.Clamp(currentRenderedCount, 0, totalCount);
        if (safeCurrent >= totalCount)
        {
            return totalCount;
        }

        int step = safeCurrent == 0
            ? Math.Max(1, initialBatchSize)
            : Math.Max(1, incrementalBatchSize);

        return Math.Min(totalCount, safeCurrent + step);
    }

    private static string BuildCompactClusterNodeKey(List<UnifiedFootageItem> itemsSorted)
    {
        var keys = itemsSorted
            .Select(i => i.UniqueKey)
            .OrderBy(k => k, StringComparer.Ordinal);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string k in keys)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(k);
            hash.AppendData(utf8);
            hash.AppendData("|"u8);
        }

        byte[] digest = hash.GetHashAndReset();
        return $"CLUSTER::{itemsSorted.Count}::{Convert.ToHexString(digest.AsSpan(0, 16))}";
    }
    public static List<FlightMapNode> BuildScreenClusters(
        IReadOnlyList<UnifiedFootageItem>? mappedItems,
        double centerLat,
        double centerLon,
        double zoom,
        double viewportWidth,
        double viewportHeight,
        double baseClusterRadiusPx = 30.0)
    {
        if (mappedItems is null || mappedItems.Count == 0 || viewportWidth <= 4 || viewportHeight <= 4)
        {
            return [];
        }

        // Shrink merge radius slightly at high zoom so nearby takeoff points separate effortlessly
        double effectiveRadius = zoom >= 17.5
            ? Math.Max(14.0, baseClusterRadiusPx * 0.55)
            : (zoom >= 15.5 ? baseClusterRadiusPx * 0.78 : baseClusterRadiusPx);
        double radiusSq = effectiveRadius * effectiveRadius;

        // Pre-project all valid items once
        var projected = new List<(UnifiedFootageItem Item, double Lat, double Lon, double Px, double Py)>(mappedItems.Count);
        foreach (var item in mappedItems)
        {
            if (!item.HasGpsCoordinates) continue;
            double lat = item.Latitude!.Value;
            double lon = item.Longitude!.Value;
            var (px, py) = TelemetryTrajectoryBuilder.ProjectToViewport(
                lat, lon, centerLat, centerLon, zoom, viewportWidth, viewportHeight);
            projected.Add((item, lat, lon, px, py));
        }

        if (projected.Count == 0)
        {
            return [];
        }

        // Greedy screen-space clustering prioritizing trajectory-bearing & newest clips as cluster seeds
        var ordered = projected
            .OrderByDescending(p => p.Item.HasSrt)
            .ThenByDescending(p => p.Item.CaptureTimeLocal)
            .ThenBy(p => p.Item.UniqueKey, StringComparer.Ordinal)
            .ToList();

        var buckets = new List<ClusterBucket>();

        foreach (var entry in ordered)
        {
            ClusterBucket? bestBucket = null;
            double bestDistSq = radiusSq;

            foreach (var bucket in buckets)
            {
                double dx = entry.Px - bucket.MeanPx;
                double dy = entry.Py - bucket.MeanPy;
                double dSq = (dx * dx) + (dy * dy);
                if (dSq <= bestDistSq)
                {
                    bestDistSq = dSq;
                    bestBucket = bucket;
                }
            }

            if (bestBucket is not null)
            {
                bestBucket.Add(entry.Item, entry.Lat, entry.Lon, entry.Px, entry.Py);
            }
            else
            {
                var created = new ClusterBucket();
                created.Add(entry.Item, entry.Lat, entry.Lon, entry.Px, entry.Py);
                buckets.Add(created);
            }
        }

        var nodes = new List<FlightMapNode>(buckets.Count);
        foreach (var b in buckets)
        {
            var itemsSorted = b.Items
                .OrderByDescending(i => i.HasSrt)
                .ThenByDescending(i => i.CaptureTimeLocal)
                .ThenBy(i => i.FileName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var primary = itemsSorted[0];
            double spanMeters = TelemetryTrajectoryBuilder.HaversineMeters(b.MinLat, b.MinLon, b.MaxLat, b.MaxLon);

            // When a node represents a single clip OR tightly co-located clips (<= 5m), anchor at the exact first GPS point
            // so the marker aligns pixel-perfectly with the start of the flight path.
            double anchorLat;
            double anchorLon;
            if (itemsSorted.Count == 1 || spanMeters <= 5.0)
            {
                anchorLat = primary.Latitude!.Value;
                anchorLon = primary.Longitude!.Value;
            }
            else
            {
                anchorLat = b.SumLat / b.Items.Count;
                anchorLon = b.SumLon / b.Items.Count;
            }

            var (screenX, screenY) = TelemetryTrajectoryBuilder.ProjectToViewport(
                anchorLat, anchorLon, centerLat, centerLon, zoom, viewportWidth, viewportHeight);

            string nodeKey = itemsSorted.Count == 1
                ? $"PIN::{primary.UniqueKey}"
                : BuildCompactClusterNodeKey(itemsSorted);

            nodes.Add(new FlightMapNode
            {
                NodeKey = nodeKey,
                AnchorLatitude = anchorLat,
                AnchorLongitude = anchorLon,
                ScreenX = screenX,
                ScreenY = screenY,
                MinLatitude = b.MinLat,
                MaxLatitude = b.MaxLat,
                MinLongitude = b.MinLon,
                MaxLongitude = b.MaxLon,
                GeographicSpanMeters = spanMeters,
                Items = itemsSorted,
                PrimaryItem = primary,
                SourceCategory = ClassifyNodeSource(itemsSorted),
                HasAnyTrajectory = itemsSorted.Any(i => i.HasSrt)
            });
        }

        return nodes;
    }

    private static FlightNodeSourceCategory ClassifyNodeSource(IReadOnlyList<UnifiedFootageItem> items)
    {
        bool anyCloudOnly = false;
        bool anyLocalOnly = false;
        bool anyBoth = false;

        foreach (var item in items)
        {
            if (item.HasCloudCopy && item.HasLocalSource)
            {
                anyBoth = true;
            }
            else if (item.HasCloudCopy)
            {
                anyCloudOnly = true;
            }
            else if (item.HasLocalSource)
            {
                anyLocalOnly = true;
            }
        }

        if (anyCloudOnly && !anyLocalOnly && !anyBoth) return FlightNodeSourceCategory.CloudOnly;
        if (anyLocalOnly && !anyCloudOnly && !anyBoth) return FlightNodeSourceCategory.MemoryCardOnly;
        if (anyBoth && !anyCloudOnly && !anyLocalOnly) return FlightNodeSourceCategory.SyncedBoth;
        return FlightNodeSourceCategory.Mixed;
    }

    private sealed class ClusterBucket
    {
        public List<UnifiedFootageItem> Items { get; } = [];
        public double SumLat { get; private set; }
        public double SumLon { get; private set; }
        public double SumPx { get; private set; }
        public double SumPy { get; private set; }
        public double MinLat { get; private set; } = double.MaxValue;
        public double MaxLat { get; private set; } = double.MinValue;
        public double MinLon { get; private set; } = double.MaxValue;
        public double MaxLon { get; private set; } = double.MinValue;

        public double MeanPx => SumPx / Items.Count;
        public double MeanPy => SumPy / Items.Count;

        public void Add(UnifiedFootageItem item, double lat, double lon, double px, double py)
        {
            Items.Add(item);
            SumLat += lat;
            SumLon += lon;
            SumPx += px;
            SumPy += py;
            if (lat < MinLat) MinLat = lat;
            if (lat > MaxLat) MaxLat = lat;
            if (lon < MinLon) MinLon = lon;
            if (lon > MaxLon) MaxLon = lon;
        }
    }
}
