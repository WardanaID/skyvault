using System.Collections.Concurrent;
using CommunityToolkit.Mvvm.ComponentModel;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.ViewModels;

public sealed partial class MainViewModel
{
    private readonly ConcurrentDictionary<string, DroneTrajectorySummary> _flightTrajectoryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<DroneTrajectorySummary>> _inflightTrajectoryLoads = new(StringComparer.OrdinalIgnoreCase);

    [ObservableProperty]
    private bool _isIndexingFlightCoordinates;

    private static string BuildTrajectoryCacheKey(UnifiedFootageItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.LocalSrtPath))
        {
            return $"LOCALSRT::{item.LocalSrtPath}";
        }
        if (!string.IsNullOrWhiteSpace(item.CloudFileId))
        {
            return $"CLOUDSRT::{item.CloudFileId}";
        }
        return $"ITEM::{item.UniqueKey}";
    }

    public DroneTrajectorySummary? TryGetCachedFlightTrajectory(UnifiedFootageItem item)
    {
        if (item is null) return null;
        string key = BuildTrajectoryCacheKey(item);
        return _flightTrajectoryCache.TryGetValue(key, out var cached) ? cached : null;
    }

    public async Task<DroneTrajectorySummary> GetOrLoadFlightTrajectoryAsync(
        UnifiedFootageItem item,
        CancellationToken ct = default)
    {
        if (item is null || !item.HasSrt)
        {
            return DroneTrajectorySummary.Empty;
        }

        string cacheKey = BuildTrajectoryCacheKey(item);
        if (_flightTrajectoryCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var sharedTask = _inflightTrajectoryLoads.GetOrAdd(
            cacheKey,
            _ => LoadAndSimplifyFlightTrajectoryCoreAsync(item, cacheKey));

        try
        {
            return await sharedTask.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (sharedTask.IsCompleted)
            {
                _inflightTrajectoryLoads.TryRemove(cacheKey, out _);
            }
        }
    }

    private async Task<DroneTrajectorySummary> LoadAndSimplifyFlightTrajectoryCoreAsync(
        UnifiedFootageItem item,
        string cacheKey)
    {
        try
        {
            string? srtPath = !string.IsNullOrWhiteSpace(item.LocalSrtPath) && File.Exists(item.LocalSrtPath)
                ? item.LocalSrtPath
                : null;

            if (srtPath is null && !string.IsNullOrWhiteSpace(item.StagingFilePath))
            {
                string stagedSrt = Path.ChangeExtension(item.StagingFilePath, ".SRT");
                if (File.Exists(stagedSrt))
                {
                    srtPath = stagedSrt;
                }
            }

            if (srtPath is null && !string.IsNullOrWhiteSpace(item.CloudFileId))
            {
                srtPath = CloudStreams.TryGetCachedCompanionSrtPath(item.CloudFileId);
            }

            bool triedCloudDownload = false;
            if (srtPath is null && item.CloudHasCompanionSrt && !string.IsNullOrWhiteSpace(item.CloudFileId))
            {
                triedCloudDownload = true;
                var acc = ResolveCloudAccountForItem(item);
                if (acc is not null)
                {
                    srtPath = await CloudStreams.TryFetchCompanionSrtAsync(
                        acc,
                        item.CloudFileId,
                        item.BaseName).ConfigureAwait(false);
                }
            }

            if (string.IsNullOrWhiteSpace(srtPath) || !File.Exists(srtPath))
            {
                // Do not permanently cache transient cloud download failures so retry on next hover works
                if (!triedCloudDownload)
                {
                    _flightTrajectoryCache[cacheKey] = DroneTrajectorySummary.Empty;
                }
                return DroneTrajectorySummary.Empty;
            }

            var frames = await SrtParser.ParseFileAsync(srtPath).ConfigureAwait(false);
            var fullTrajectory = TelemetryTrajectoryBuilder.Build(frames);
            var simplified = FlightMapEngine.SimplifyTrajectoryForRendering(fullTrajectory, maxPoints: 480);

            _flightTrajectoryCache[cacheKey] = simplified;
            return simplified;
        }
        catch
        {
            return DroneTrajectorySummary.Empty;
        }
    }
}
