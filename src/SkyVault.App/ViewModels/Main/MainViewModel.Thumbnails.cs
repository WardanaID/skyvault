using SkyVault.App.Services;
using SkyVault.Core.Models;

namespace SkyVault.App.ViewModels;

public sealed partial class MainViewModel
{
    private void StartLocalThumbnailEnrichment(List<UnifiedFootageItem> catalog, CancellationToken scanToken)
    {
        var itemsToEnrich = catalog
            .Where(x => x.HasLocalSource && string.IsNullOrWhiteSpace(x.ThumbnailPath))
            .ToList();
        if (itemsToEnrich.Count == 0) return;

        _ = Task.Run(async () =>
        {
            var pendingUiBatch = new List<(UnifiedFootageItem Item, EnrichedMediaResult Result)>(8);

            foreach (var item in itemsToEnrich)
            {
                if (scanToken.IsCancellationRequested) break;

                var res = await ThumbnailService.ExtractMetadataAndThumbnailOffThreadAsync(
                    item.LocalFilePath,
                    item.LocalProxyPath,
                    item.FileName,
                    item.SizeBytes,
                    item.Md5Checksum,
                    item.IsVideo,
                    item.Width,
                    item.Height,
                    item.DurationMs,
                    scanToken).ConfigureAwait(false);

                if (res is not null)
                {
                    pendingUiBatch.Add((item, res));
                }

                if (pendingUiBatch.Count >= 6)
                {
                    var batchSnapshot = pendingUiBatch.ToArray();
                    pendingUiBatch.Clear();
                    ApplyThumbnailBatchOnUi(batchSnapshot);
                }
            }

            if (pendingUiBatch.Count > 0 && !scanToken.IsCancellationRequested)
            {
                var finalBatch = pendingUiBatch.ToArray();
                ApplyThumbnailBatchOnUi(finalBatch);
            }
        }, scanToken);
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
                item.Width = res.Width;
                item.Height = res.Height;
                item.DurationMs = res.DurationMs;
                if (!string.IsNullOrWhiteSpace(res.ThumbnailPath) && string.IsNullOrWhiteSpace(item.ThumbnailPath))
                {
                    item.ThumbnailPath = res.ThumbnailPath;
                }
            }
        });
    }
}
