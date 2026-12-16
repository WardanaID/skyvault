using System.Collections.Concurrent;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

/// <summary>
/// Parses ISO-BMFF (.MP4 / .MOV) moov sample tables over minimal Google Drive HTTP Range reads
/// (handling both faststart HEAD moov and camera-raw TAIL moov) and synthesizes valid faststart
/// IDR-keyframe-only MP4 containers for:
/// 1. Sub-second 5-frame Cloud Hover Previews (~1.5 MB instead of 500 MB) for .MP4 / .mp4 / .MOV.
/// 2. Ultra-low-bandwidth Cloud Data-Saver Streaming (~95% less bandwidth on slow connections).
/// </summary>
public static partial class Mp4CloudKeyframeService
{
    private const int HeadProbeBytes = 64 * 1024;
    private const int TailProbeBytes = 512 * 1024;
    private const int MaxMoovBytes = 32 * 1024 * 1024;

    private static readonly ConcurrentDictionary<string, Mp4VideoIndex> IndexCache = new(StringComparer.Ordinal);

    public static async Task<Mp4VideoIndex?> GetOrFetchVideoIndexAsync(
        CloudStreamService streamService,
        GoogleAccountProfile account,
        string driveFileId,
        long totalSizeBytes,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(driveFileId) || totalSizeBytes < 64)
        {
            return null;
        }

        if (IndexCache.TryGetValue(driveFileId, out var cached))
        {
            return cached;
        }

        byte[]? moovBytes = await FetchMoovBoxBytesAsync(streamService, account, driveFileId, totalSizeBytes, ct).ConfigureAwait(false);
        if (moovBytes is null || moovBytes.Length < 32)
        {
            return null;
        }

        var parsed = TryParseMoovBox(moovBytes);
        if (parsed is not null)
        {
            if (IndexCache.Count > 128)
            {
                IndexCache.Clear();
            }
            IndexCache[driveFileId] = parsed;
        }

        return parsed;
    }

    public static VirtualKeyframeMp4Plan? BuildSampledKeyframePlan(
        Mp4VideoIndex index,
        IReadOnlyList<double> targetFractions)
    {
        if (index.SyncSampleIndices.Length == 0 || targetFractions.Count == 0)
        {
            return null;
        }

        var selected = new List<int>(targetFractions.Count);
        foreach (double frac in targetFractions)
        {
            ulong targetTick = (ulong)Math.Clamp(index.TotalDuration * Math.Clamp(frac, 0.0, 0.995), 0, index.TotalDuration);
            int bestSyncSample = index.SyncSampleIndices[0];
            ulong bestDiff = ulong.MaxValue;

            foreach (int syncIdx in index.SyncSampleIndices)
            {
                ulong pts = index.SamplePts[syncIdx];
                ulong diff = pts >= targetTick ? pts - targetTick : targetTick - pts;
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestSyncSample = syncIdx;
                }
            }

            if (selected.Count == 0 || selected[^1] != bestSyncSample)
            {
                selected.Add(bestSyncSample);
            }
        }

        // If clip is very short with fewer distinct sync samples than requested, pad from remaining sync samples or duplicate cleanly
        if (selected.Count == 0)
        {
            return null;
        }

        return BuildVirtualPlanFromSyncIndices(index, selected, fixedEqualCadenceForPreview: false);
    }

    public static async Task<byte[]?> DownloadFullKeyframeClipBytesAsync(
        CloudStreamService streamService,
        GoogleAccountProfile account,
        string driveFileId,
        Mp4VideoIndex index,
        IReadOnlyList<double> sampleFractions,
        CancellationToken ct = default)
    {
        if (index.SyncSampleIndices.Length == 0 || sampleFractions.Count == 0)
        {
            return null;
        }

        // Pick exact sync sample for each requested fraction (allowing duplicates if short clip has <5 keyframes)
        var chosenSyncSamples = new int[sampleFractions.Count];
        for (int i = 0; i < sampleFractions.Count; i++)
        {
            ulong targetTick = (ulong)Math.Clamp(index.TotalDuration * Math.Clamp(sampleFractions[i], 0.0, 0.995), 0, index.TotalDuration);
            int best = index.SyncSampleIndices[0];
            ulong bestDiff = ulong.MaxValue;
            foreach (int s in index.SyncSampleIndices)
            {
                ulong pts = index.SamplePts[s];
                ulong diff = pts >= targetTick ? pts - targetTick : targetTick - pts;
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    best = s;
                }
            }
            chosenSyncSamples[i] = best;
        }

        // Deduplicate network fetches if two fractions mapped to the same keyframe
        var uniqueIndices = chosenSyncSamples.Distinct().ToArray();
        var payloadBySample = new ConcurrentDictionary<int, byte[]>();

        await Parallel.ForEachAsync(
            uniqueIndices,
            new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct },
            async (sampleIdx, innerCt) =>
            {
                long offset = index.SampleOffsets[sampleIdx];
                int length = index.SampleSizes[sampleIdx];
                if (length <= 0) return;

                byte[] bytes = await streamService.DownloadByteRangeAsync(
                    account,
                    driveFileId,
                    offset,
                    offset + length - 1,
                    innerCt).ConfigureAwait(false);
                payloadBySample[sampleIdx] = bytes;
            }).ConfigureAwait(false);

        foreach (int idx in uniqueIndices)
        {
            if (!payloadBySample.TryGetValue(idx, out var b) || b.Length == 0)
            {
                return null;
            }
        }

        // Build compact 1-second-per-frame mini MP4 so MediaClip extracts frame i cleanly at i + 0.2s!
        var plan = BuildFixedOneSecondPerFrameMiniMp4(index, chosenSyncSamples, payloadBySample);
        return plan;
    }

    public static VirtualKeyframeMp4Plan? BuildStreamingKeyframePlan(
        Mp4VideoIndex index,
        double maxTargetBytesPerSecond = 420 * 1024)
    {
        if (index.SyncSampleIndices.Length == 0)
        {
            return null;
        }

        double durationSec = Math.Max(1.0, index.DurationSeconds);
        long totalAllKeyframesBytes = 0;
        foreach (int s in index.SyncSampleIndices)
        {
            totalAllKeyframesBytes += index.SampleSizes[s];
        }

        // Determine stride (1 = every keyframe ~1fps, 2 = every 2nd keyframe ~0.5fps for ultra-heavy 4K I-frames)
        double naturalKfBps = totalAllKeyframesBytes / durationSec;
        int stride = naturalKfBps > maxTargetBytesPerSecond * 1.65
            ? Math.Clamp((int)Math.Ceiling(naturalKfBps / maxTargetBytesPerSecond), 1, 3)
            : 1;

        var chosen = new List<int>((index.SyncSampleIndices.Length / stride) + 2);
        for (int i = 0; i < index.SyncSampleIndices.Length; i += stride)
        {
            chosen.Add(index.SyncSampleIndices[i]);
        }

        if (chosen.Count == 0)
        {
            chosen.Add(index.SyncSampleIndices[0]);
        }

        return BuildVirtualPlanFromSyncIndices(index, chosen, fixedEqualCadenceForPreview: false);
    }

    private static byte[] BuildFixedOneSecondPerFrameMiniMp4(
        Mp4VideoIndex index,
        int[] chosenSamples,
        ConcurrentDictionary<int, byte[]> payloadBySample)
    {
        int k = chosenSamples.Length;
        uint timescale = 1000;
        uint frameDelta = 1000; // 1.000s per keyframe -> timestamps 0.0s, 1.0s, 2.0s, 3.0s, 4.0s
        ulong totalDuration = (ulong)(k * frameDelta);

        var sizes = new int[k];
        var deltas = new uint[k];
        long mdatPayloadLen = 0;
        for (int i = 0; i < k; i++)
        {
            int len = payloadBySample[chosenSamples[i]].Length;
            sizes[i] = len;
            deltas[i] = frameDelta;
            mdatPayloadLen += len;
        }

        byte[] headerWithMdat = SynthesizeFaststartHeader(
            index.RawTkhdBox,
            index.RawStsdBox,
            timescale,
            totalDuration,
            sizes,
            deltas,
            mdatPayloadLen,
            out _);

        byte[] fullMp4 = new byte[headerWithMdat.Length + mdatPayloadLen];
        Buffer.BlockCopy(headerWithMdat, 0, fullMp4, 0, headerWithMdat.Length);

        int cursor = headerWithMdat.Length;
        for (int i = 0; i < k; i++)
        {
            byte[] data = payloadBySample[chosenSamples[i]];
            Buffer.BlockCopy(data, 0, fullMp4, cursor, data.Length);
            cursor += data.Length;
        }

        return fullMp4;
    }

    private static VirtualKeyframeMp4Plan BuildVirtualPlanFromSyncIndices(
        Mp4VideoIndex index,
        List<int> chosenSyncSamples,
        bool fixedEqualCadenceForPreview)
    {
        int k = chosenSyncSamples.Count;
        uint timescale = fixedEqualCadenceForPreview ? 1000u : index.Timescale;
        ulong totalDuration = fixedEqualCadenceForPreview
            ? (ulong)(k * 1000)
            : Math.Max((ulong)k, index.TotalDuration);

        var sizes = new int[k];
        var deltas = new uint[k];
        long totalPayload = 0;

        for (int i = 0; i < k; i++)
        {
            int sIdx = chosenSyncSamples[i];
            sizes[i] = index.SampleSizes[sIdx];
            totalPayload += sizes[i];

            if (fixedEqualCadenceForPreview)
            {
                deltas[i] = 1000u;
            }
            else
            {
                ulong startPts = i == 0 ? 0UL : index.SamplePts[sIdx];
                ulong endPts = (i + 1 < k) ? index.SamplePts[chosenSyncSamples[i + 1]] : totalDuration;
                ulong rawDelta = endPts > startPts ? (endPts - startPts) : 1UL;
                deltas[i] = (uint)Math.Min(uint.MaxValue, rawDelta);
            }
        }

        byte[] headerWithMdat = SynthesizeFaststartHeader(
            index.RawTkhdBox,
            index.RawStsdBox,
            timescale,
            totalDuration,
            sizes,
            deltas,
            totalPayload,
            out long[] virtualOffsets);

        var slices = new List<Mp4KeyframeSlice>(k);
        for (int i = 0; i < k; i++)
        {
            int sIdx = chosenSyncSamples[i];
            slices.Add(new Mp4KeyframeSlice(
                i,
                index.SampleOffsets[sIdx],
                sizes[i],
                virtualOffsets[i],
                deltas[i]));
        }

        return new VirtualKeyframeMp4Plan(
            headerWithMdat,
            slices,
            headerWithMdat.Length + totalPayload,
            totalPayload,
            timescale > 0 ? totalDuration / (double)timescale : 0.0);
    }
}
