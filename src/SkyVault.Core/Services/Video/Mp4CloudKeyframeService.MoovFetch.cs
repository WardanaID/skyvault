using System.Buffers.Binary;
using System.Text;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public static partial class Mp4CloudKeyframeService
{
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
}
