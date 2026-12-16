using System.Buffers.Binary;
using System.Text;

namespace SkyVault.Core.Services;

public static partial class Mp4CloudKeyframeService
{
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
}
