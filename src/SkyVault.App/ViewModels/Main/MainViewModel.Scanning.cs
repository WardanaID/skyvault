using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.ViewModels;

public sealed partial class MainViewModel
{
    private CancellationTokenSource? _activeScanCts;

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private string _statusBannerText = string.Empty;

    [RelayCommand]
    public Task TriggerRescanAsync()
    {
        _ = Task.Run(ScanAllSourcesAndRebuildTimelineAsync);
        return Task.CompletedTask;
    }

    public async Task ScanAllSourcesAndRebuildTimelineAsync()
    {
        var prevCts = Interlocked.Exchange(ref _activeScanCts, new CancellationTokenSource());
        prevCts?.Cancel();
        prevCts?.Dispose();
        var scanToken = _activeScanCts!.Token;

        try
        {
            RunOnUi(() =>
            {
                IsScanning = true;
                StatusBannerText = Loc["ScanSourcesStatus"];
            });

            var (detectedDrives, watchedRecords, allScannedLocal, uncachedLocals, cloudFiles, jobs, footageGeoMap, labelSnapshots, persistedTags, localMediaCacheMap) = await Task.Run(async () =>
            {
                await GeocodingService.EnsureCacheLoadedAsync().ConfigureAwait(false);
                var geoMap = await Database.LoadAllFootageGeoCacheAsync().ConfigureAwait(false);
                var labels = await Database.LoadAllFootageLabelsAsync().ConfigureAwait(false);
                var pTags = await Database.LoadAllPersistedTagSummariesAsync().ConfigureAwait(false);
                var mediaCache = await Database.LoadAllLocalMediaCacheAsync().ConfigureAwait(false);

                var drives = Scanner.GetDetectedRemovableDrives();
                var watched = await Database.GetWatchedFoldersAsync().ConfigureAwait(false);
                var locals = new List<ScannedLocalFootage>();

                foreach (var drive in drives)
                {
                    scanToken.ThrowIfCancellationRequested();
                    var found = await Scanner.ScanDirectoryAsync(drive.DriveRoot, drive.VolumeSerial, isRemovableDrive: true, scanToken).ConfigureAwait(false);
                    locals.AddRange(found);
                }

                foreach (var wf in watched)
                {
                    scanToken.ThrowIfCancellationRequested();
                    if (Directory.Exists(wf.FolderPath))
                    {
                        var found = await Scanner.ScanDirectoryAsync(wf.FolderPath, wf.FolderPath, isRemovableDrive: false, scanToken).ConfigureAwait(false);
                        locals.AddRange(found);
                    }
                }

                locals = locals
                    .GroupBy(f => f.PrimaryFilePath, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .ToList();

                var cacheMap = await Database.LoadAllHashCacheAsync().ConfigureAwait(false);
                var cFiles = await Database.GetActiveCloudFilesAsync().ConfigureAwait(false);
                var dbJobs = await Database.GetUploadJobsAsync().ConfigureAwait(false);

                var cloudSizes = cFiles
                    .Where(cf => !cf.IsTrashed && cf.SizeBytes > 0)
                    .Select(cf => cf.SizeBytes)
                    .ToHashSet();

                var needHash = new List<ScannedLocalFootage>();

                foreach (var item in locals)
                {
                    if (cacheMap.TryGetValue((item.VolumeId, item.RelativePath), out var cached) &&
                        cached.SizeBytes == item.SizeBytes &&
                        cached.LastWriteUtcTicks == item.LastWriteUtcTicks &&
                        !string.IsNullOrWhiteSpace(cached.Md5Checksum))
                    {
                        item.Md5Checksum = cached.Md5Checksum;
                    }
                    else if (cloudSizes.Contains(item.SizeBytes))
                    {
                        needHash.Add(item);
                    }
                }

                return (drives, watched, locals, needHash, cFiles, dbJobs, geoMap, labels, pTags, mediaCache);
            }, scanToken).ConfigureAwait(false);

            var initialUnified = await Task.Run(
                () => BuildAndHydrateCatalogAsync(allScannedLocal, cloudFiles, jobs, footageGeoMap, labelSnapshots, localMediaCacheMap, detectedDrives, watchedRecords),
                scanToken).ConfigureAwait(false);

            HookSelectionListeners(initialUnified);
            _masterCatalog = initialUnified;

            RunOnUi(() =>
            {
                _persistedTagSummaries = persistedTags;
                RemovableDrives.Clear();
                foreach (var d in detectedDrives) RemovableDrives.Add(d);
                PrimarySdCard = RemovableDrives.FirstOrDefault(d => d.IsDroneCard) ?? RemovableDrives.FirstOrDefault();
                HasDetectedSdCard = PrimarySdCard is not null;

                WatchedFolders.Clear();
                foreach (var w in watchedRecords) WatchedFolders.Add(w);

                RebuildFilteredGroupsOnUi();

                if (uncachedLocals.Count == 0)
                {
                    IsScanning = false;
                    StatusBannerText = string.Empty;
                }
                else
                {
                    StatusBannerText = Loc.Format("ScanVerifyDuplicatesFormat", uncachedLocals.Count);
                }
            });

            if (uncachedLocals.Count > 0)
            {
                await ComputeUncachedDuplicateHashesAsync(uncachedLocals, scanToken).ConfigureAwait(false);

                var reconciled = await Task.Run(async () =>
                {
                    var refreshedLabels = await Database.LoadAllFootageLabelsAsync().ConfigureAwait(false);
                    return await BuildAndHydrateCatalogAsync(
                        allScannedLocal,
                        cloudFiles,
                        jobs,
                        footageGeoMap,
                        refreshedLabels,
                        localMediaCacheMap,
                        detectedDrives,
                        watchedRecords).ConfigureAwait(false);
                }, scanToken).ConfigureAwait(false);

                HookSelectionListeners(reconciled);
                _masterCatalog = reconciled;

                RunOnUi(() =>
                {
                    RebuildFilteredGroupsOnUi();
                    IsScanning = false;
                    StatusBannerText = string.Empty;
                });
            }

            StartLocalThumbnailEnrichment(_masterCatalog, scanToken);
            await StartCloudThumbnailEnrichmentAsync(_masterCatalog, scanToken).ConfigureAwait(false);

            _ = Task.Run(() => EnrichMissingLocationsInBackgroundAsync(_masterCatalog, scanToken), scanToken);
            _ = Task.Run(() => SyncAllAccountsCloudLabelsInBackgroundAsync(scanToken), scanToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                IsScanning = false;
                StatusBannerText = string.Empty;
                RaiseToast(Loc.Format("ScanStoppedToastFormat", ex.Message));
            });
        }
    }

    private async Task<List<UnifiedFootageItem>> BuildAndHydrateCatalogAsync(
        List<ScannedLocalFootage> allScannedLocal,
        List<CloudFileRecord> cloudFiles,
        List<UploadJobRecord> jobs,
        Dictionary<string, (double Latitude, double Longitude, string LocationName)> footageGeoMap,
        List<FootageLabelSnapshot> labelSnapshots,
        Dictionary<(string VolumeId, string RelativePath), SkyVault.Core.Data.LocalMediaCacheEntry> localMediaCacheMap,
        List<RemovableDriveSummary> detectedDrives,
        List<WatchedFolderRecord> watchedRecords)
    {
        var cat = ComparisonEngine.BuildUnifiedCatalog(allScannedLocal, cloudFiles, jobs);
        foreach (var item in cat)
        {
            // 1. Instant hydration from SQLite local_media_cache (dimensions, duration, cached thumbnail)
            if (!string.IsNullOrWhiteSpace(item.LocalVolumeId) &&
                !string.IsNullOrWhiteSpace(item.LocalRelativePath) &&
                localMediaCacheMap.TryGetValue((item.LocalVolumeId, item.LocalRelativePath), out var cachedMedia) &&
                cachedMedia.SizeBytes == item.SizeBytes &&
                cachedMedia.LastWriteUtcTicks == item.LocalLastWriteUtcTicks)
            {
                if (item.Width <= 0 && cachedMedia.Width > 0) item.Width = cachedMedia.Width;
                if (item.Height <= 0 && cachedMedia.Height > 0) item.Height = cachedMedia.Height;
                if (item.DurationMs <= 0 && cachedMedia.DurationMs > 0) item.DurationMs = cachedMedia.DurationMs;
                if (string.IsNullOrWhiteSpace(item.ThumbnailPath) &&
                    ThumbnailCachePathResolver.IsValidCachedThumbnailFile(cachedMedia.ThumbnailPath, deleteIfCorrupt: true))
                {
                    item.ThumbnailPath = cachedMedia.ThumbnailPath;
                }
            }

            // 2. Validate existing ThumbnailPath (e.g. cloud_files cache) so 0-byte or deleted files never render blank
            if (!string.IsNullOrWhiteSpace(item.ThumbnailPath) &&
                !ThumbnailCachePathResolver.IsValidCachedThumbnailFile(item.ThumbnailPath, deleteIfCorrupt: false))
            {
                item.ThumbnailPath = null;
            }

            // 3. Resolve from source-drive .skyvault-cache\thumbs\ or app-local LocalThumbs
            if (string.IsNullOrWhiteSpace(item.ThumbnailPath))
            {
                item.ThumbnailPath = ThumbnailService.TryResolveCachedThumbnail(item);
            }
        }

        var linkedGeo = HydrateCachedAndLocalLocations(cat, footageGeoMap);
        if (linkedGeo.Count > 0)
        {
            await Database.UpsertFootageGeoBatchAsync(linkedGeo).ConfigureAwait(false);
        }

        var linkedLabels = FootageLabelEngine.HydrateCatalogLabels(cat, labelSnapshots);
        if (linkedLabels.Count > 0)
        {
            await Database.LinkFootageLabelKeysBatchAsync(linkedLabels).ConfigureAwait(false);
        }

        var healedCloudCaptures = CollectHealedCloudCaptureTimes(cat, cloudFiles);
        if (healedCloudCaptures.Count > 0)
        {
            await Database.UpdateCloudFileCaptureTimesBatchAsync(healedCloudCaptures).ConfigureAwait(false);
        }

        FootageComparisonEngine.UpdateRemovableDriveMetrics(detectedDrives, cat);
        UpdateWatchedFolderCounts(watchedRecords, cat);
        return cat;
    }

    private async Task ComputeUncachedDuplicateHashesAsync(List<ScannedLocalFootage> uncachedLocals, CancellationToken scanToken)
    {
        long lastStatusTick = 0;
        int done = 0;
        int totalToHash = uncachedLocals.Count;

        await Task.Run(async () =>
        {
            foreach (var uncached in uncachedLocals)
            {
                scanToken.ThrowIfCancellationRequested();
                done++;

                long nowTick = Environment.TickCount64;
                if (nowTick - lastStatusTick >= 200 || done == totalToHash)
                {
                    lastStatusTick = nowTick;
                    int capturedDone = done;
                    string capturedName = uncached.FileName;
                    RunOnUi(() => StatusBannerText = Loc.Format("ScanVerifyProgressFormat", capturedDone, totalToHash, capturedName));
                }

                string md5 = await StreamingHashService.ComputeFileMd5Async(uncached.PrimaryFilePath, null, scanToken).ConfigureAwait(false);
                uncached.Md5Checksum = md5;
                await Database.UpsertCachedMd5Async(
                    uncached.VolumeId,
                    uncached.RelativePath,
                    uncached.SizeBytes,
                    uncached.LastWriteUtcTicks,
                    md5).ConfigureAwait(false);
            }
        }, scanToken).ConfigureAwait(false);
    }

    private List<(string DriveFileId, DateTime CaptureTimeUtc)> CollectHealedCloudCaptureTimes(
        IList<UnifiedFootageItem> catalog,
        IReadOnlyList<CloudFileRecord> rawCloudFiles)
    {
        var cloudById = rawCloudFiles
            .Where(c => !string.IsNullOrWhiteSpace(c.DriveFileId))
            .GroupBy(c => c.DriveFileId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var healed = new List<(string DriveFileId, DateTime CaptureTimeUtc)>();

        foreach (var item in catalog)
        {
            if (string.IsNullOrWhiteSpace(item.CloudFileId)) continue;

            // If a Cloud-Only clip has a cached companion .SRT with an embedded camera timestamp, refine its CaptureTimeLocal
            if (!item.HasLocalSource)
            {
                string? cachedSrt = CloudStreams.TryGetCachedCompanionSrtPath(item.CloudFileId);
                if (!string.IsNullOrWhiteSpace(cachedSrt) &&
                    FootageTimestampResolver.TryExtractTimestampFromSrtFile(cachedSrt, out var srtLocal) &&
                    srtLocal < item.CaptureTimeLocal)
                {
                    item.CaptureTimeLocal = srtLocal;
                }
            }

            if (!FootageTimestampResolver.IsPlausibleCaptureTime(item.CaptureTimeLocal)) continue;
            if (!cloudById.TryGetValue(item.CloudFileId, out var dbCloud)) continue;

            DateTime itemUtc = FootageTimestampResolver.NormalizeUtcCaptureTime(item.CaptureTimeLocal);
            DateTime dbUtc = FootageTimestampResolver.NormalizeUtcCaptureTime(dbCloud.CaptureTimeUtc);

            // Persist exact capture timestamp back to cloud_files when local SD/watched source or SRT healed a stale sync/fallback timestamp
            bool sameDayLocalRefinement = item.HasLocalSource &&
                                          DateOnly.FromDateTime(item.CaptureTimeLocal) == DateOnly.FromDateTime(dbUtc.ToLocalTime());
            if (Math.Abs((itemUtc - dbUtc).TotalSeconds) > 30.0 && (itemUtc < dbUtc || sameDayLocalRefinement))
            {
                dbCloud.CaptureTimeUtc = itemUtc;
                healed.Add((item.CloudFileId, itemUtc));
            }
        }

        return healed;
    }

    private static void UpdateWatchedFolderCounts(List<WatchedFolderRecord> watchedRecords, List<UnifiedFootageItem> unified)
    {
        foreach (var wf in watchedRecords)
        {
            var inFolder = unified.Where(u => u.LocalFilePath?.StartsWith(wf.FolderPath, StringComparison.OrdinalIgnoreCase) == true).ToList();
            wf.TotalClips = inFolder.Count;
            wf.SyncedClips = inFolder.Count(u => u.IsSyncedSafe);
            wf.PendingClips = inFolder.Count(u => !u.IsSyncedSafe);
            wf.NotifyLocalizationChanged();
        }
    }
}
