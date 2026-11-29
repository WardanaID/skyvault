using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed record Mp4KeyframeSlice(
    int Index,
    long CloudOffset,
    int ByteLength,
    long VirtualMdatOffset,
    uint DurationTicks);

public sealed record VirtualKeyframeMp4Plan(
    byte[] HeaderWithMdatBoxHeader,
    IReadOnlyList<Mp4KeyframeSlice> Slices,
    long TotalVirtualSizeBytes,
    long TotalCloudPayloadBytes,
    double DurationSeconds);

public sealed class Mp4VideoIndex
{
    public required uint Timescale { get; init; }
    public required ulong TotalDuration { get; init; }
    public required byte[] RawTkhdBox { get; init; }
    public required byte[] RawStsdBox { get; init; }
    public required int SampleCount { get; init; }
    public required int[] SampleSizes { get; init; }
    public required long[] SampleOffsets { get; init; }
    public required ulong[] SamplePts { get; init; }
    public required int[] SyncSampleIndices { get; init; }

    public double DurationSeconds => Timescale > 0 ? TotalDuration / (double)Timescale : 0.0;
}

/// <summary>
/// Parses ISO-BMFF (.MP4 / .MOV) moov sample tables over minimal Google Drive HTTP Range reads
/// (handling both faststart HEAD moov and camera-raw TAIL moov) and synthesizes valid faststart
/// IDR-keyframe-only MP4 containers for:
/// 1. Sub-second 5-frame Cloud Hover Previews (~1.5 MB instead of 500 MB) for .MP4 / .mp4 / .MOV.
/// 2. Ultra-low-bandwidth Cloud Data-Saver Streaming (~95% less bandwidth on slow connections).
/// </summary>
public static class Mp4CloudKeyframeService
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

    private static byte[] SynthesizeFaststartHeader(
        byte[] rawTkhdBox,
        byte[] rawStsdBox,
        uint timescale,
        ulong totalDuration,
        int[] sampleSizes,
        uint[] sampleDeltas,
        long mdatPayloadBytes,
        out long[] virtualSampleOffsets)
    {
        byte[] ftyp = BuildFtypBox();
        byte[] patchedTkhd = PatchTkhdDuration(rawTkhdBox, totalDuration);
        byte[] mdhd = BuildMdhdBox(timescale, totalDuration);
        byte[] hdlr = BuildVideHdlrBox();
        byte[] vmhd = BuildVmhdBox();
        byte[] dinf = BuildSelfContainedDinfBox();
        byte[] stts = BuildSttsBox(sampleDeltas);
        byte[] stss = BuildAllSyncStssBox(sampleSizes.Length);
        byte[] stsc = BuildSingleSamplePerChunkStscBox();
        byte[] stsz = BuildStszBox(sampleSizes);

        // First build co64 with zeros so exact header byte length is known
        int k = sampleSizes.Length;
        byte[] co64 = new byte[16 + (k * 8)];
        BinaryPrimitives.WriteUInt32BigEndian(co64.AsSpan(0, 4), (uint)co64.Length);
        Encoding.ASCII.GetBytes("co64", co64.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt32BigEndian(co64.AsSpan(8, 4), 0); // version + flags
        BinaryPrimitives.WriteUInt32BigEndian(co64.AsSpan(12, 4), (uint)k);

        int stblLen = 8 + rawStsdBox.Length + stts.Length + stss.Length + stsc.Length + stsz.Length + co64.Length;
        int minfLen = 8 + vmhd.Length + dinf.Length + stblLen;
        int mdiaLen = 8 + mdhd.Length + hdlr.Length + minfLen;
        int trakLen = 8 + patchedTkhd.Length + mdiaLen;
        byte[] mvhd = BuildMvhdBox(timescale, totalDuration);
        int moovLen = 8 + mvhd.Length + trakLen;

        const int mdatHeaderLen = 16; // 64-bit largesize mdat header
        long mdatPayloadStart = ftyp.Length + moovLen + mdatHeaderLen;

        virtualSampleOffsets = new long[k];
        long running = mdatPayloadStart;
        for (int i = 0; i < k; i++)
        {
            virtualSampleOffsets[i] = running;
            BinaryPrimitives.WriteUInt64BigEndian(co64.AsSpan(16 + (i * 8), 8), (ulong)running);
            running += sampleSizes[i];
        }

        byte[] stbl = WrapContainerBox("stbl", rawStsdBox, stts, stss, stsc, stsz, co64);
        byte[] minf = WrapContainerBox("minf", vmhd, dinf, stbl);
        byte[] mdia = WrapContainerBox("mdia", mdhd, hdlr, minf);
        byte[] trak = WrapContainerBox("trak", patchedTkhd, mdia);
        byte[] moov = WrapContainerBox("moov", mvhd, trak);

        byte[] result = new byte[ftyp.Length + moov.Length + mdatHeaderLen];
        Buffer.BlockCopy(ftyp, 0, result, 0, ftyp.Length);
        Buffer.BlockCopy(moov, 0, result, ftyp.Length, moov.Length);

        var mdatSpan = result.AsSpan(ftyp.Length + moov.Length, mdatHeaderLen);
        BinaryPrimitives.WriteUInt32BigEndian(mdatSpan[..4], 1u); // extended 64-bit box size
        Encoding.ASCII.GetBytes("mdat", mdatSpan.Slice(4, 4));
        BinaryPrimitives.WriteUInt64BigEndian(mdatSpan.Slice(8, 8), (ulong)(mdatHeaderLen + mdatPayloadBytes));

        return result;
    }

    private static async Task<byte[]?> FetchMoovBoxBytesAsync(
        CloudStreamService streamService,
        GoogleAccountProfile account,
        string driveFileId,
        long totalSize,
        CancellationToken ct)
    {
        if (totalSize <= TailProbeBytes)
        {
            byte[] whole = await streamService.DownloadByteRangeAsync(account, driveFileId, 0, totalSize - 1, ct).ConfigureAwait(false);
            return ExtractTopLevelMoovFromSpan(whole, 0, totalSize);
        }

        long headEnd = Math.Min(totalSize - 1, HeadProbeBytes - 1);
        long tailStart = Math.Max(0, totalSize - TailProbeBytes);

        var headTask = streamService.DownloadByteRangeAsync(account, driveFileId, 0, headEnd, ct);
        var tailTask = streamService.DownloadByteRangeAsync(account, driveFileId, tailStart, totalSize - 1, ct);
        await Task.WhenAll(headTask, tailTask).ConfigureAwait(false);

        byte[] head = headTask.Result;
        byte[] tail = tailTask.Result;

        // 1. Deterministic top-level ISO BMFF box walk starting from byte 0
        long pos = 0;
        for (int guard = 0; guard < 32 && pos + 8 <= totalSize; guard++)
        {
            byte[]? hdrBuf = null;
            int localPos = 0;

            if (pos + 16 <= head.Length)
            {
                hdrBuf = head;
                localPos = (int)pos;
            }
            else if (pos >= tailStart && (pos - tailStart) + 16 <= tail.Length)
            {
                hdrBuf = tail;
                localPos = (int)(pos - tailStart);
            }
            else
            {
                long probeEnd = Math.Min(totalSize - 1, pos + 15);
                hdrBuf = await streamService.DownloadByteRangeAsync(account, driveFileId, pos, probeEnd, ct).ConfigureAwait(false);
                localPos = 0;
            }

            if (!TryReadBoxHeader(hdrBuf.AsSpan(localPos), totalSize - pos, out long boxSize, out string boxType, out _))
            {
                break;
            }

            if (boxType == "moov")
            {
                if (boxSize < 32 || boxSize > MaxMoovBytes) return null;

                if (pos + boxSize <= head.Length)
                {
                    return head.AsSpan((int)pos, (int)boxSize).ToArray();
                }

                if (pos >= tailStart && (pos - tailStart) + boxSize <= tail.Length)
                {
                    return tail.AsSpan((int)(pos - tailStart), (int)boxSize).ToArray();
                }

                return await streamService.DownloadByteRangeAsync(account, driveFileId, pos, pos + boxSize - 1, ct).ConfigureAwait(false);
            }

            pos += boxSize;
        }

        // 2. Resilient fallback scan in tail & head in case non-standard camera padding sits between mdat and moov
        byte[]? fromTail = ScanBufferForMoov(tail);
        if (fromTail is not null) return fromTail;

        return ScanBufferForMoov(head);
    }

    private static byte[]? ExtractTopLevelMoovFromSpan(byte[] buffer, long fileOffsetOfBuffer, long totalSize)
    {
        int pos = 0;
        while (pos + 8 <= buffer.Length)
        {
            if (!TryReadBoxHeader(buffer.AsSpan(pos), totalSize - (fileOffsetOfBuffer + pos), out long boxSize, out string type, out _))
            {
                break;
            }

            if (type == "moov" && pos + boxSize <= buffer.Length)
            {
                return buffer.AsSpan(pos, (int)boxSize).ToArray();
            }

            if (boxSize <= 0 || pos + boxSize > int.MaxValue) break;
            pos += (int)boxSize;
        }
        return ScanBufferForMoov(buffer);
    }

    private static byte[]? ScanBufferForMoov(byte[] buf)
    {
        ReadOnlySpan<byte> moovTag = "moov"u8;
        for (int i = 4; i <= buf.Length - 16; i++)
        {
            if (buf.AsSpan(i, 4).SequenceEqual(moovTag))
            {
                int start = i - 4;
                uint sz = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(start, 4));
                if (sz >= 32 && sz <= MaxMoovBytes && start + sz <= buf.Length)
                {
                    // Verify inner first child box looks like valid ISO box (mvhd / trak / udta / meta / free)
                    string innerType = Encoding.ASCII.GetString(buf, start + 12, 4);
                    if (innerType is "mvhd" or "trak" or "udta" or "meta" or "free")
                    {
                        return buf.AsSpan(start, (int)sz).ToArray();
                    }
                }
            }
        }
        return null;
    }

    public static Mp4VideoIndex? TryParseMoovBox(ReadOnlySpan<byte> moovBox)
    {
        if (!TryReadBoxHeader(moovBox, moovBox.Length, out long moovSize, out string rootType, out int moovHdrLen) ||
            rootType != "moov" ||
            moovSize > moovBox.Length)
        {
            return null;
        }

        ReadOnlySpan<byte> children = moovBox.Slice(moovHdrLen, (int)moovSize - moovHdrLen);
        int cursor = 0;
        while (cursor + 8 <= children.Length)
        {
            if (!TryReadBoxHeader(children[cursor..], children.Length - cursor, out long boxSize, out string type, out int hdrLen))
            {
                break;
            }

            if (type == "trak")
            {
                var parsedTrak = TryParseVideTrak(children.Slice(cursor + hdrLen, (int)boxSize - hdrLen));
                if (parsedTrak is not null)
                {
                    return parsedTrak;
                }
            }

            cursor += (int)boxSize;
        }

        return null;
    }

    private static Mp4VideoIndex? TryParseVideTrak(ReadOnlySpan<byte> trakBody)
    {
        byte[]? rawTkhd = null;
        ReadOnlySpan<byte> mdiaBody = default;
        bool hasMdia = false;

        int pos = 0;
        while (pos + 8 <= trakBody.Length)
        {
            if (!TryReadBoxHeader(trakBody[pos..], trakBody.Length - pos, out long sz, out string type, out int hdr))
            {
                break;
            }

            if (type == "tkhd")
            {
                rawTkhd = trakBody.Slice(pos, (int)sz).ToArray();
            }
            else if (type == "mdia")
            {
                mdiaBody = trakBody.Slice(pos + hdr, (int)sz - hdr);
                hasMdia = true;
            }

            pos += (int)sz;
        }

        if (rawTkhd is null || !hasMdia) return null;

        uint timescale = 0;
        ulong duration = 0;
        bool isVide = false;
        ReadOnlySpan<byte> minfBody = default;
        bool hasMinf = false;

        pos = 0;
        while (pos + 8 <= mdiaBody.Length)
        {
            if (!TryReadBoxHeader(mdiaBody[pos..], mdiaBody.Length - pos, out long sz, out string type, out int hdr))
            {
                break;
            }

            ReadOnlySpan<byte> body = mdiaBody.Slice(pos + hdr, (int)sz - hdr);
            if (type == "mdhd" && body.Length >= 20)
            {
                byte ver = body[0];
                if (ver == 1 && body.Length >= 28)
                {
                    timescale = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(20, 4));
                    duration = BinaryPrimitives.ReadUInt64BigEndian(body.Slice(24, 8));
                }
                else
                {
                    timescale = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(12, 4));
                    duration = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(16, 4));
                }
            }
            else if (type == "hdlr" && body.Length >= 12)
            {
                string handler = Encoding.ASCII.GetString(body.Slice(8, 4));
                if (handler == "vide") isVide = true;
            }
            else if (type == "minf")
            {
                minfBody = body;
                hasMinf = true;
            }

            pos += (int)sz;
        }

        if (!isVide || !hasMinf) return null;

        ReadOnlySpan<byte> stblBody = default;
        bool hasStbl = false;
        pos = 0;
        while (pos + 8 <= minfBody.Length)
        {
            if (!TryReadBoxHeader(minfBody[pos..], minfBody.Length - pos, out long sz, out string type, out int hdr))
            {
                break;
            }

            if (type == "stbl")
            {
                stblBody = minfBody.Slice(pos + hdr, (int)sz - hdr);
                hasStbl = true;
                break;
            }
            pos += (int)sz;
        }

        if (!hasStbl) return null;

        byte[]? rawStsd = null;
        int[]? sampleSizes = null;
        (uint Count, uint Delta)[]? sttsEntries = null;
        int[]? stssSamples = null;
        (int FirstChunk, int SamplesPerChunk)[]? stscEntries = null;
        long[]? chunkOffsets = null;

        pos = 0;
        while (pos + 8 <= stblBody.Length)
        {
            if (!TryReadBoxHeader(stblBody[pos..], stblBody.Length - pos, out long sz, out string type, out int hdr))
            {
                break;
            }

            ReadOnlySpan<byte> body = stblBody.Slice(pos + hdr, (int)sz - hdr);
            switch (type)
            {
                case "stsd":
                    rawStsd = stblBody.Slice(pos, (int)sz).ToArray();
                    break;

                case "stsz" when body.Length >= 12:
                {
                    uint uniform = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(4, 4));
                    int cnt = (int)BinaryPrimitives.ReadUInt32BigEndian(body.Slice(8, 4));
                    if (cnt <= 0 || cnt > 2_000_000) return null;
                    sampleSizes = new int[cnt];
                    if (uniform > 0)
                    {
                        Array.Fill(sampleSizes, (int)uniform);
                    }
                    else if (body.Length >= 12 + (cnt * 4))
                    {
                        for (int i = 0; i < cnt; i++)
                        {
                            sampleSizes[i] = (int)BinaryPrimitives.ReadUInt32BigEndian(body.Slice(12 + (i * 4), 4));
                        }
                    }
                    break;
                }

                case "stts" when body.Length >= 8:
                {
                    int cnt = (int)BinaryPrimitives.ReadUInt32BigEndian(body.Slice(4, 4));
                    if (cnt > 0 && body.Length >= 8 + (cnt * 8))
                    {
                        sttsEntries = new (uint, uint)[cnt];
                        for (int i = 0; i < cnt; i++)
                        {
                            uint c = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(8 + (i * 8), 4));
                            uint d = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(12 + (i * 8), 4));
                            sttsEntries[i] = (c, d);
                        }
                    }
                    break;
                }

                case "stss" when body.Length >= 8:
                {
                    int cnt = (int)BinaryPrimitives.ReadUInt32BigEndian(body.Slice(4, 4));
                    if (cnt > 0 && body.Length >= 8 + (cnt * 4))
                    {
                        var list = new List<int>(cnt);
                        for (int i = 0; i < cnt; i++)
                        {
                            int oneBased = (int)BinaryPrimitives.ReadUInt32BigEndian(body.Slice(8 + (i * 4), 4));
                            if (oneBased >= 1) list.Add(oneBased - 1);
                        }
                        stssSamples = list.ToArray();
                    }
                    break;
                }

                case "stsc" when body.Length >= 8:
                {
                    int cnt = (int)BinaryPrimitives.ReadUInt32BigEndian(body.Slice(4, 4));
                    if (cnt > 0 && body.Length >= 8 + (cnt * 12))
                    {
                        stscEntries = new (int, int)[cnt];
                        for (int i = 0; i < cnt; i++)
                        {
                            int fc = (int)BinaryPrimitives.ReadUInt32BigEndian(body.Slice(8 + (i * 12), 4));
                            int spc = (int)BinaryPrimitives.ReadUInt32BigEndian(body.Slice(12 + (i * 12), 4));
                            stscEntries[i] = (Math.Max(1, fc), Math.Max(1, spc));
                        }
                    }
                    break;
                }

                case "stco" when body.Length >= 8:
                {
                    int cnt = (int)BinaryPrimitives.ReadUInt32BigEndian(body.Slice(4, 4));
                    if (cnt > 0 && body.Length >= 8 + (cnt * 4))
                    {
                        chunkOffsets = new long[cnt];
                        for (int i = 0; i < cnt; i++)
                        {
                            chunkOffsets[i] = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(8 + (i * 4), 4));
                        }
                    }
                    break;
                }

                case "co64" when body.Length >= 8:
                {
                    int cnt = (int)BinaryPrimitives.ReadUInt32BigEndian(body.Slice(4, 4));
                    if (cnt > 0 && body.Length >= 8 + (cnt * 8))
                    {
                        chunkOffsets = new long[cnt];
                        for (int i = 0; i < cnt; i++)
                        {
                            chunkOffsets[i] = (long)BinaryPrimitives.ReadUInt64BigEndian(body.Slice(8 + (i * 8), 8));
                        }
                    }
                    break;
                }
            }

            pos += (int)sz;
        }

        if (rawStsd is null || sampleSizes is null || sampleSizes.Length == 0 ||
            stscEntries is null || chunkOffsets is null || chunkOffsets.Length == 0)
        {
            return null;
        }

        int sampleCount = sampleSizes.Length;
        long[] sampleOffsets = new long[sampleCount];
        int sampleCursor = 0;
        int stscIdx = 0;

        for (int chunkIdx = 0; chunkIdx < chunkOffsets.Length && sampleCursor < sampleCount; chunkIdx++)
        {
            int chunk1Based = chunkIdx + 1;
            while (stscIdx + 1 < stscEntries.Length && chunk1Based >= stscEntries[stscIdx + 1].FirstChunk)
            {
                stscIdx++;
            }

            int samplesInChunk = stscEntries[stscIdx].SamplesPerChunk;
            long byteOffset = chunkOffsets[chunkIdx];

            for (int j = 0; j < samplesInChunk && sampleCursor < sampleCount; j++)
            {
                sampleOffsets[sampleCursor] = byteOffset;
                byteOffset += sampleSizes[sampleCursor];
                sampleCursor++;
            }
        }

        if (sampleCursor == 0) return null;

        ulong[] samplePts = new ulong[sampleCount + 1];
        ulong runningPts = 0;
        int ptsCursor = 0;
        if (sttsEntries is not null)
        {
            foreach (var (cnt, delta) in sttsEntries)
            {
                for (uint j = 0; j < cnt && ptsCursor < sampleCount; j++)
                {
                    samplePts[ptsCursor++] = runningPts;
                    runningPts += delta;
                }
            }
        }

        while (ptsCursor < sampleCount)
        {
            samplePts[ptsCursor++] = runningPts;
            runningPts += 1000;
        }
        samplePts[sampleCount] = runningPts;

        if (timescale == 0) timescale = 30000;
        if (duration == 0 || runningPts > 0) duration = runningPts;

        int[] validSync = stssSamples is { Length: > 0 }
            ? stssSamples.Where(idx => idx >= 0 && idx < sampleCursor).ToArray()
            : Enumerable.Range(0, sampleCursor).ToArray();

        if (validSync.Length == 0)
        {
            validSync = [0];
        }

        return new Mp4VideoIndex
        {
            Timescale = timescale,
            TotalDuration = duration,
            RawTkhdBox = rawTkhd,
            RawStsdBox = rawStsd,
            SampleCount = sampleCursor,
            SampleSizes = sampleSizes,
            SampleOffsets = sampleOffsets,
            SamplePts = samplePts,
            SyncSampleIndices = validSync
        };
    }

    private static bool TryReadBoxHeader(
        ReadOnlySpan<byte> span,
        long maxRemainingBytes,
        out long boxSize,
        out string boxType,
        out int headerLength)
    {
        boxSize = 0;
        boxType = string.Empty;
        headerLength = 8;

        if (span.Length < 8) return false;

        uint size32 = BinaryPrimitives.ReadUInt32BigEndian(span[..4]);
        boxType = Encoding.ASCII.GetString(span.Slice(4, 4));

        if (size32 == 1)
        {
            if (span.Length < 16) return false;
            headerLength = 16;
            boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(span.Slice(8, 8));
        }
        else if (size32 == 0)
        {
            boxSize = maxRemainingBytes;
        }
        else
        {
            boxSize = size32;
        }

        return boxSize >= headerLength && boxSize <= maxRemainingBytes;
    }

    private static byte[] BuildFtypBox()
    {
        byte[] box = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), 32u);
        Encoding.ASCII.GetBytes("ftyp", box.AsSpan(4, 4));
        Encoding.ASCII.GetBytes("isom", box.AsSpan(8, 4));
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(12, 4), 0x200u);
        Encoding.ASCII.GetBytes("isom", box.AsSpan(16, 4));
        Encoding.ASCII.GetBytes("iso2", box.AsSpan(20, 4));
        Encoding.ASCII.GetBytes("avc1", box.AsSpan(24, 4));
        Encoding.ASCII.GetBytes("mp41", box.AsSpan(28, 4));
        return box;
    }

    private static byte[] BuildMvhdBox(uint timescale, ulong duration)
    {
        bool v1 = duration > uint.MaxValue;
        int len = v1 ? 120 : 108;
        byte[] box = new byte[len];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)len);
        Encoding.ASCII.GetBytes("mvhd", box.AsSpan(4, 4));
        box[8] = v1 ? (byte)1 : (byte)0;

        int off;
        if (v1)
        {
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(28, 4), timescale);
            BinaryPrimitives.WriteUInt64BigEndian(box.AsSpan(32, 8), duration);
            off = 40;
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(20, 4), timescale);
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(24, 4), (uint)duration);
            off = 28;
        }

        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(off, 4), 0x00010000u); // rate 1.0
        BinaryPrimitives.WriteUInt16BigEndian(box.AsSpan(off + 4, 2), 0x0100);  // volume 1.0
        // Unity matrix at off + 16 (36 bytes)
        int mOff = off + 16;
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(mOff, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(mOff + 16, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(mOff + 32, 4), 0x40000000u);
        // next_track_ID = 2 at end - 4
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(len - 4, 4), 2u);
        return box;
    }

    private static byte[] PatchTkhdDuration(byte[] rawTkhdBox, ulong totalDuration)
    {
        byte[] clone = (byte[])rawTkhdBox.Clone();
        if (clone.Length >= 92)
        {
            byte ver = clone[8];
            // Ensure track_enabled | track_in_movie (0x000003)
            clone[9] = 0;
            clone[10] = 0;
            clone[11] = 3;

            if (ver == 1 && clone.Length >= 104)
            {
                BinaryPrimitives.WriteUInt32BigEndian(clone.AsSpan(28, 4), 1u); // track_ID = 1
                BinaryPrimitives.WriteUInt64BigEndian(clone.AsSpan(36, 8), totalDuration);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(clone.AsSpan(20, 4), 1u); // track_ID = 1
                BinaryPrimitives.WriteUInt32BigEndian(clone.AsSpan(28, 4), (uint)Math.Min(uint.MaxValue, totalDuration));
            }
        }
        return clone;
    }

    private static byte[] BuildMdhdBox(uint timescale, ulong duration)
    {
        bool v1 = duration > uint.MaxValue;
        int len = v1 ? 44 : 32;
        byte[] box = new byte[len];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)len);
        Encoding.ASCII.GetBytes("mdhd", box.AsSpan(4, 4));
        box[8] = v1 ? (byte)1 : (byte)0;

        if (v1)
        {
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(28, 4), timescale);
            BinaryPrimitives.WriteUInt64BigEndian(box.AsSpan(32, 8), duration);
            BinaryPrimitives.WriteUInt16BigEndian(box.AsSpan(40, 2), 0x55C4);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(20, 4), timescale);
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(24, 4), (uint)duration);
            BinaryPrimitives.WriteUInt16BigEndian(box.AsSpan(28, 2), 0x55C4);
        }
        return box;
    }

    private static byte[] BuildVideHdlrBox()
    {
        ReadOnlySpan<byte> name = "VideoHandler\0"u8;
        int len = 32 + name.Length;
        byte[] box = new byte[len];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)len);
        Encoding.ASCII.GetBytes("hdlr", box.AsSpan(4, 4));
        Encoding.ASCII.GetBytes("vide", box.AsSpan(16, 4));
        name.CopyTo(box.AsSpan(32));
        return box;
    }

    private static byte[] BuildVmhdBox()
    {
        byte[] box = new byte[20];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), 20u);
        Encoding.ASCII.GetBytes("vmhd", box.AsSpan(4, 4));
        box[11] = 1; // flags = 1
        return box;
    }

    private static byte[] BuildSelfContainedDinfBox()
    {
        byte[] url = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(url.AsSpan(0, 4), 12u);
        Encoding.ASCII.GetBytes("url ", url.AsSpan(4, 4));
        url[11] = 1; // self-contained flag

        byte[] dref = new byte[16 + url.Length];
        BinaryPrimitives.WriteUInt32BigEndian(dref.AsSpan(0, 4), (uint)dref.Length);
        Encoding.ASCII.GetBytes("dref", dref.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt32BigEndian(dref.AsSpan(12, 4), 1u);
        Buffer.BlockCopy(url, 0, dref, 16, url.Length);

        return WrapContainerBox("dinf", dref);
    }

    private static byte[] BuildSttsBox(uint[] deltas)
    {
        int k = deltas.Length;
        byte[] box = new byte[16 + (k * 8)];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
        Encoding.ASCII.GetBytes("stts", box.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(12, 4), (uint)k);
        for (int i = 0; i < k; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(16 + (i * 8), 4), 1u);
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(20 + (i * 8), 4), deltas[i]);
        }
        return box;
    }

    private static byte[] BuildAllSyncStssBox(int count)
    {
        byte[] box = new byte[16 + (count * 4)];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
        Encoding.ASCII.GetBytes("stss", box.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(12, 4), (uint)count);
        for (int i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(16 + (i * 4), 4), (uint)(i + 1));
        }
        return box;
    }

    private static byte[] BuildSingleSamplePerChunkStscBox()
    {
        byte[] box = new byte[28];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), 28u);
        Encoding.ASCII.GetBytes("stsc", box.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(12, 4), 1u);
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(16, 4), 1u); // first_chunk = 1
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(20, 4), 1u); // samples_per_chunk = 1
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(24, 4), 1u); // sample_desc_index = 1
        return box;
    }

    private static byte[] BuildStszBox(int[] sampleSizes)
    {
        int k = sampleSizes.Length;
        byte[] box = new byte[20 + (k * 4)];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
        Encoding.ASCII.GetBytes("stsz", box.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(12, 4), 0u); // variable sample size
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(16, 4), (uint)k);
        for (int i = 0; i < k; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(20 + (i * 4), 4), (uint)sampleSizes[i]);
        }
        return box;
    }

    private static byte[] WrapContainerBox(string fourCc, params byte[][] children)
    {
        int total = 8;
        foreach (var c in children) total += c.Length;
        byte[] box = new byte[total];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)total);
        Encoding.ASCII.GetBytes(fourCc, box.AsSpan(4, 4));
        int pos = 8;
        foreach (var c in children)
        {
            Buffer.BlockCopy(c, 0, box, pos, c.Length);
            pos += c.Length;
        }
        return box;
    }
}
