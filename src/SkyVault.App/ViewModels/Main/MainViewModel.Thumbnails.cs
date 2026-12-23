using System.Collections.Concurrent;
using SkyVault.App.Services;
using SkyVault.Core.Data;
using SkyVault.Core.Models;

namespace SkyVault.App.ViewModels;

public sealed partial class MainViewModel
{
    private readonly object _thumbQueueLock = new();
    private readonly Stack<(UnifiedFootageItem Item, bool ForceRegenerate)> _highPriorityLocalThumbs = new();
    private readonly Queue<(UnifiedFootageItem Item, bool ForceRegenerate)> _backgroundLocalThumbs = new();
    private readonly HashSet<string> _queuedHighPriorityKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _queuedBackgroundKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _inFlightLocalThumbKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _regeneratedThumbKeys = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _localThumbSignal = new(0, int.MaxValue);
    private CancellationTokenSource? _localThumbWorkersCts;

    /// <summary>
    /// Boosts a currently visible footage card to the front of the local thumbnail extraction queue
    /// (LIFO order so wherever the user stops scrolling renders immediately).
    /// </summary>
    public void PrioritizeThumbnailExtraction(UnifiedFootageItem? item)
    {
        if (item is null || !item.HasLocalSource) return;

        bool missingThumb = string.IsNullOrWhiteSpace(item.ThumbnailPath);
        bool missingMeta = item.Width <= 0 || (item.IsVideo && item.DurationMs <= 0);
        if (!missingThumb && !missingMeta) return;

        EnqueueLocalThumbnailWork(item, highPriority: true, forceRegenerate: false);
    }

    /// <summary>
    /// Self-healing hook invoked if a card's Image control fails to decode its cached thumbnail file.
    /// Evicts the broken image from RAM/disk cache and immediately schedules a fresh extraction.
    /// </summary>
    public void NotifyThumbnailLoadFailed(UnifiedFootageItem? item, string? failedPath)
    {
        if (item is null) return;

        ThumbnailBitmapCache.Shared.Invalidate(failedPath);

        if (!item.HasLocalSource) return;

        // Avoid infinite retry loops on genuinely unreadable media
        if (!_regeneratedThumbKeys.TryAdd(item.UniqueKey, 1))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(failedPath) && ThumbnailService.IsManagedCachePath(failedPath))
        {
            try
            {
                if (File.Exists(failedPath))
                {
                    File.Delete(failedPath);
                }
            }
            catch
            {
            }
        }

        RunOnUi(() =>
        {
            if (string.Equals(item.ThumbnailPath, failedPath, StringComparison.OrdinalIgnoreCase))
            {
                item.ThumbnailPath = null;
            }
        });

        EnqueueLocalThumbnailWork(item, highPriority: true, forceRegenerate: true);
    }

    private void EnqueueLocalThumbnailWork(UnifiedFootageItem item, bool highPriority, bool forceRegenerate)
    {
        if (_inFlightLocalThumbKeys.ContainsKey(item.UniqueKey) && !forceRegenerate)
        {
            return;
        }

        bool signaled = false;
        lock (_thumbQueueLock)
        {
            if (highPriority)
            {
                if (_queuedHighPriorityKeys.Add(item.UniqueKey) || forceRegenerate)
                {
                    _highPriorityLocalThumbs.Push((item, forceRegenerate));
                    signaled = true;
                }
            }
            else
            {
                if (!_queuedHighPriorityKeys.Contains(item.UniqueKey) && _queuedBackgroundKeys.Add(item.UniqueKey))
                {
                    _backgroundLocalThumbs.Enqueue((item, forceRegenerate));
                    signaled = true;
                }
            }
        }

        if (signaled)
        {
            _localThumbSignal.Release();
        }
    }

    private void StartLocalThumbnailEnrichment(List<UnifiedFootageItem> catalog, CancellationToken scanToken)
    {
        var prevWorkers = Interlocked.Exchange(
            ref _localThumbWorkersCts,
            CancellationTokenSource.CreateLinkedTokenSource(scanToken));
        try { prevWorkers?.Cancel(); } catch { }
        try { prevWorkers?.Dispose(); } catch { }

        var workerToken = _localThumbWorkersCts!.Token;

        lock (_thumbQueueLock)
        {
            _highPriorityLocalThumbs.Clear();
            _backgroundLocalThumbs.Clear();
            _queuedHighPriorityKeys.Clear();
            _queuedBackgroundKeys.Clear();
            while (_localThumbSignal.CurrentCount > 0)
            {
                _localThumbSignal.Wait(0);
            }
        }
        _inFlightLocalThumbKeys.Clear();
        _regeneratedThumbKeys.Clear();

        var itemsToEnrich = catalog
            .Where(x => x.HasLocalSource &&
                        (string.IsNullOrWhiteSpace(x.ThumbnailPath) ||
                         x.Width <= 0 ||
                         (x.IsVideo && x.DurationMs <= 0)))
            .ToList();

        // Always start workers so on-demand viewport / self-healing requests can also run anytime
        int workerCount = Math.Clamp(Environment.ProcessorCount / 2, 2, 3);
        var uiBatchLock = new object();
        var pendingUiBatch = new List<(UnifiedFootageItem Item, EnrichedMediaResult Result)>(12);
        var dbBatchLock = new object();
        var pendingDbBatch = new List<LocalMediaCacheEntry>(24);

        foreach (var item in itemsToEnrich)
        {
            EnqueueLocalThumbnailWork(item, highPriority: false, forceRegenerate: false);
        }

        void FlushUiBatch(bool force)
        {
            (UnifiedFootageItem Item, EnrichedMediaResult Result)[]? snap = null;
            lock (uiBatchLock)
            {
                if (pendingUiBatch.Count > 0 && (force || pendingUiBatch.Count >= 6))
                {
                    snap = pendingUiBatch.ToArray();
                    pendingUiBatch.Clear();
                }
            }

            if (snap is not null && !workerToken.IsCancellationRequested)
            {
                ApplyThumbnailBatchOnUi(snap);
            }
        }

        async Task FlushDbBatchAsync(bool force)
        {
            LocalMediaCacheEntry[]? snap = null;
            lock (dbBatchLock)
            {
                if (pendingDbBatch.Count > 0 && (force || pendingDbBatch.Count >= 20))
                {
                    snap = pendingDbBatch.ToArray();
                    pendingDbBatch.Clear();
                }
            }

            if (snap is not null)
            {
                try
                {
                    await Database.UpsertLocalMediaCacheBatchAsync(snap).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        for (int w = 0; w < workerCount; w++)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!workerToken.IsCancellationRequested)
                    {
                        bool signaled = await _localThumbSignal.WaitAsync(750, workerToken).ConfigureAwait(false);
                        if (!signaled)
                        {
                            FlushUiBatch(force: true);
                            await FlushDbBatchAsync(force: true).ConfigureAwait(false);
                            continue;
                        }

                        UnifiedFootageItem? item = null;
                        bool isHighPriority = false;
                        bool forceRegenerate = false;

                        lock (_thumbQueueLock)
                        {
                            if (_highPriorityLocalThumbs.Count > 0)
                            {
                                (item, forceRegenerate) = _highPriorityLocalThumbs.Pop();
                                _queuedHighPriorityKeys.Remove(item.UniqueKey);
                                isHighPriority = true;
                            }
                            else if (_backgroundLocalThumbs.Count > 0)
                            {
                                (item, forceRegenerate) = _backgroundLocalThumbs.Dequeue();
                                _queuedBackgroundKeys.Remove(item.UniqueKey);
                            }
                        }

                        if (item is null) continue;
                        if (!_inFlightLocalThumbKeys.TryAdd(item.UniqueKey, 1)) continue;

                        try
                        {
                            // Re-check in case another pass already populated everything
                            if (!forceRegenerate &&
                                !string.IsNullOrWhiteSpace(item.ThumbnailPath) &&
                                item.Width > 0 &&
                                (!item.IsVideo || item.DurationMs > 0))
                            {
                                continue;
                            }

                            var res = await ThumbnailService
                                .ExtractMetadataAndThumbnailOffThreadAsync(item, forceRegenerate, workerToken)
                                .ConfigureAwait(false);

                            if (res is null) continue;

                            if (isHighPriority)
                            {
                                // Immediately reflect viewport-visible thumbnails on UI without waiting for a full batch
                                ApplyThumbnailBatchOnUi([(item, res)]);
                            }
                            else
                            {
                                lock (uiBatchLock)
                                {
                                    pendingUiBatch.Add((item, res));
                                }
                                FlushUiBatch(force: false);
                            }

                            if (!string.IsNullOrWhiteSpace(item.LocalVolumeId) &&
                                !string.IsNullOrWhiteSpace(item.LocalRelativePath))
                            {
                                lock (dbBatchLock)
                                {
                                    pendingDbBatch.Add(new LocalMediaCacheEntry(
                                        item.LocalVolumeId,
                                        item.LocalRelativePath,
                                        item.SizeBytes,
                                        item.LocalLastWriteUtcTicks,
                                        res.Width,
                                        res.Height,
                                        res.DurationMs,
                                        res.ThumbnailPath));
                                }
                                await FlushDbBatchAsync(force: false).ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            _inFlightLocalThumbKeys.TryRemove(item.UniqueKey, out _);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
                finally
                {
                    FlushUiBatch(force: true);
                    await FlushDbBatchAsync(force: true).ConfigureAwait(false);
                }
            }, workerToken);
        }
    }

    private async Task StartCloudThumbnailEnrichmentAsync(List<UnifiedFootageItem> catalog, CancellationToken scanToken)
    {
        // Enrich Cloud-Only items missing local thumbnails by fetching & caching Google Drive high-DPI thumbnails
        var cloudItemsMissingThumb = catalog
            .Where(x => !x.HasLocalSource && string.IsNullOrWhiteSpace(x.ThumbnailPath) && !string.IsNullOrWhiteSpace(x.CloudFileId))
            .ToList();

        if (cloudItemsMissingThumb.Count == 0) return;

        var accountsSnapshot = await Database.GetAccountsAsync().ConfigureAwait(false);
        _ = Task.Run(async () =>
        {
            var batchLock = new object();
            var pendingCloudBatch = new List<(UnifiedFootageItem Item, string CachedPath)>(6);

            await Parallel.ForEachAsync(
                cloudItemsMissingThumb,
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = scanToken },
                async (cloudItem, innerCt) =>
                {
                    var acc = accountsSnapshot.FirstOrDefault(a => a.AccountId == cloudItem.CloudAccountId)
                              ?? accountsSnapshot.FirstOrDefault(a => string.Equals(a.Email, cloudItem.CloudAccountEmail, StringComparison.OrdinalIgnoreCase))
                              ?? accountsSnapshot.FirstOrDefault();
                    if (acc is null) return;

                    string destJpg = ThumbnailService.GetCanonicalThumbCachePath(
                        cloudItem.CloudMd5Checksum ?? cloudItem.Md5Checksum,
                        cloudItem.CloudFileId,
                        cloudItem.FileName,
                        cloudItem.SizeBytes);

                    string? downloaded = await CloudStreams.TryFetchAndCacheCloudThumbnailAsync(
                        acc,
                        cloudItem.CloudFileId!,
                        destJpg,
                        innerCt).ConfigureAwait(false);

                    if (string.IsNullOrWhiteSpace(downloaded)) return;

                    await Database.UpdateCloudFileThumbnailPathAsync(cloudItem.CloudFileId!, downloaded).ConfigureAwait(false);

                    (UnifiedFootageItem Item, string Path)[]? flushSnap = null;
                    lock (batchLock)
                    {
                        pendingCloudBatch.Add((cloudItem, downloaded));
                        if (pendingCloudBatch.Count >= 4)
                        {
                            flushSnap = pendingCloudBatch.ToArray();
                            pendingCloudBatch.Clear();
                        }
                    }

                    if (flushSnap is not null)
                    {
                        RunOnUi(() =>
                        {
                            foreach (var (it, path) in flushSnap)
                            {
                                if (string.IsNullOrWhiteSpace(it.ThumbnailPath)) it.ThumbnailPath = path;
                            }
                        });
                    }
                }).ConfigureAwait(false);

            (UnifiedFootageItem Item, string Path)[]? finalSnap = null;
            lock (batchLock)
            {
                if (pendingCloudBatch.Count > 0)
                {
                    finalSnap = pendingCloudBatch.ToArray();
                    pendingCloudBatch.Clear();
                }
            }

            if (finalSnap is not null && !scanToken.IsCancellationRequested)
            {
                RunOnUi(() =>
                {
                    foreach (var (it, path) in finalSnap)
                    {
                        if (string.IsNullOrWhiteSpace(it.ThumbnailPath)) it.ThumbnailPath = path;
                    }
                });
            }
        }, scanToken);
    }

    private void ApplyThumbnailBatchOnUi((UnifiedFootageItem Item, EnrichedMediaResult Result)[] batch)
    {
        RunOnUi(() =>
        {
            foreach (var (item, res) in batch)
            {
                if (res.Width > 0 && item.Width <= 0) item.Width = res.Width;
                if (res.Height > 0 && item.Height <= 0) item.Height = res.Height;
                if (res.DurationMs > 0 && item.DurationMs <= 0) item.DurationMs = res.DurationMs;
                if (!string.IsNullOrWhiteSpace(res.ThumbnailPath) &&
                    !string.Equals(item.ThumbnailPath, res.ThumbnailPath, StringComparison.OrdinalIgnoreCase))
                {
                    item.ThumbnailPath = res.ThumbnailPath;
                }
            }
        });
    }
}
