using System.Buffers.Binary;
using System.Text;

namespace SkyVault.Core.Services;

public static partial class Mp4CloudKeyframeService
{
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
