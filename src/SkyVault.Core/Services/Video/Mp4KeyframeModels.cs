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
