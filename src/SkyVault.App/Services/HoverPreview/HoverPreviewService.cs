using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Services;

/// <summary>
/// Ultra-lightweight YouTube/Google-Photos style multi-frame hover preview extractor &amp; disk cache.
/// - Zero idle memory: stores 5 compact 320x180 JPEG keyframes (~12 KB each) on disk per video.
/// - Strictly serialized (1 extraction slot) and immediately cancellable when mouse leaves a card.
/// - Supports ALL uppercase/lowercase .MP4, .mp4, .MOV, and .LRV/.LRF videos:
///   1. Local SD/PC: extracts directly from primary .MP4/.MOV via GPU MediaComposition (with headless player fallback for .LRV/.LRF).
///   2. Cloud-Only Google Drive: parses MP4 moov index (HEAD or TAIL) via Mp4CloudKeyframeService and downloads ONLY the 5 IDR keyframes (~1.5 MB instead of 500 MB) in parallel!
/// </summary>
public sealed partial class HoverPreviewService
{
    public const int FrameCount = 5;
    private const int PreviewWidth = 320;
    private const int PreviewHeight = 180;
    private static readonly double[] SampleFractions = [0.12, 0.30, 0.50, 0.70, 0.88];

    private readonly string _hoverCacheRoot;
    private readonly SemaphoreSlim _extractionGate = new(1, 1);

    public HoverPreviewService()
    {
        _hoverCacheRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkyVault",
            "HoverFrames");
        Directory.CreateDirectory(_hoverCacheRoot);
        _ = Task.Run(CleanupIncompleteCacheDirs);
    }

    private void CleanupIncompleteCacheDirs()
    {
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(_hoverCacheRoot))
            {
                bool complete = true;
                for (int i = 0; i < FrameCount; i++)
                {
                    if (!File.Exists(Path.Combine(dir, $"f{i}.jpg")))
                    {
                        complete = false;
                        break;
                    }
                }

                if (!complete)
                {
                    try { Directory.Delete(dir, recursive: true); } catch { }
                }
            }
        }
        catch
        {
        }
    }

    public string[]? TryGetCachedFrames(UnifiedFootageItem item)
    {
        if (!item.IsVideo) return null;
        string folder = GetItemFrameDir(item);
        if (!Directory.Exists(folder)) return null;

        var paths = new string[FrameCount];
        for (int i = 0; i < FrameCount; i++)
        {
            string p = Path.Combine(folder, $"f{i}.jpg");
            if (!File.Exists(p)) return null;
            paths[i] = p;
        }
        return paths;
    }

    public async Task<string[]?> GetOrGenerateHoverFramesAsync(
        UnifiedFootageItem item,
        CloudStreamService cloudStreams,
        GoogleAccountProfile? cloudAccount,
        CancellationToken ct)
    {
        if (!item.IsVideo) return null;

        var existing = TryGetCachedFrames(item);
        if (existing is not null) return existing;

        await _extractionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            existing = TryGetCachedFrames(item);
            if (existing is not null) return existing;

            string targetDir = GetItemFrameDir(item);

            // 1. Local / SD Card / Staging candidates:
            // Prefer primary .MP4/.MOV first because MediaClip natively hardware-seeks standard .MP4/.MOV extensions in <80ms
            // (whereas .LRV/.LRF custom extensions are rejected by StorageFile MediaClip and require stream fallback).
            var localCandidates = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(item.LocalFilePath) && File.Exists(item.LocalFilePath))
                localCandidates.Add(item.LocalFilePath);
            if (!string.IsNullOrWhiteSpace(item.StagingFilePath) && File.Exists(item.StagingFilePath))
                localCandidates.Add(item.StagingFilePath);
            if (!string.IsNullOrWhiteSpace(item.LocalProxyPath) && File.Exists(item.LocalProxyPath))
                localCandidates.Add(item.LocalProxyPath);

            foreach (string candidate in localCandidates)
            {
                ct.ThrowIfCancellationRequested();
                string ext = Path.GetExtension(candidate);
                bool isStandardMp4OrMov = ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                                          ext.Equals(".mov", StringComparison.OrdinalIgnoreCase);

                if (isStandardMp4OrMov)
                {
                    var frames = await TryExtractViaMediaClipAsync(candidate, targetDir, fixedOneSecCadence: false, ct).ConfigureAwait(false);
                    if (frames is not null) return frames;
                }

                // Stream fallback (handles .LRV/.LRF or any container MediaClip rejected)
                var streamFrames = await TryExtractLocalViaHeadlessPlayerAsync(candidate, item.DurationMs, targetDir, ct).ConfigureAwait(false);
                if (streamFrames is not null) return streamFrames;
            }

            // 2. Cloud-Only Google Drive Video (.MP4 / .mp4 / .MOV):
            if (cloudAccount is not null &&
                CloudStreamService.IsRealGoogleDriveFileId(item.CloudFileId) &&
                item.SizeBytes > 0)
            {
                // 2A. Fast MP4/MOV Keyframe-Only Extractor: reads tail/head moov (~256 KB) + 5 exact IDR I-frames (~1.5 MB total) in parallel!
                var fastFrames = await TryExtractCloudViaKeyframeRemuxAsync(
                    item,
                    cloudStreams,
                    cloudAccount,
                    targetDir,
                    ct).ConfigureAwait(false);
                if (fastFrames is not null) return fastFrames;

                // 2B. Fallback: Pinned-moov HTTP Range Seekable Stream + headless D3D11 surface
                var rangeFrames = await TryExtractFromCloudRangeStreamAsync(
                    item,
                    cloudStreams,
                    cloudAccount,
                    targetDir,
                    ct).ConfigureAwait(false);
                if (rangeFrames is not null) return rangeFrames;
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            _extractionGate.Release();
        }
    }

    private string GetItemFrameDir(UnifiedFootageItem item)
    {
        string rawKey = !string.IsNullOrWhiteSpace(item.Md5Checksum)
            ? item.Md5Checksum.ToLowerInvariant()
            : (!string.IsNullOrWhiteSpace(item.CloudMd5Checksum)
                ? item.CloudMd5Checksum.ToLowerInvariant()
                : (!string.IsNullOrWhiteSpace(item.CloudFileId)
                    ? item.CloudFileId
                    : $"{item.BaseName}_{item.SizeBytes}"));

        foreach (char c in Path.GetInvalidFileNameChars())
        {
            rawKey = rawKey.Replace(c, '_');
        }
        return Path.Combine(_hoverCacheRoot, rawKey);
    }
}
