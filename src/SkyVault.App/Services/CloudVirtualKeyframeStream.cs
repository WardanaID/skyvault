using System.Runtime.InteropServices.WindowsRuntime;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace SkyVault.App.Services;

/// <summary>
/// Ultra-lightweight virtual faststart MP4 IRandomAccessStream that serves synthesized ISO-BMFF
/// header + moov from RAM (0ms) and maps mdat sample offsets directly to Google Drive IDR Keyframe
/// byte ranges (~95% bandwidth reduction on slow internet while keeping 1:1 SRT telemetry timing).
/// </summary>
public sealed class CloudVirtualKeyframeStream : IRandomAccessStream
{
    private readonly SharedKeyframeCache _cache;
    private ulong _position;
    private bool _disposed;

    public CloudVirtualKeyframeStream(
        CloudStreamService streamService,
        GoogleAccountProfile account,
        string driveFileId,
        VirtualKeyframeMp4Plan plan)
    {
        _cache = new SharedKeyframeCache(streamService, account, driveFileId, plan);
    }

    private CloudVirtualKeyframeStream(SharedKeyframeCache cache, ulong initialPosition)
    {
        _cache = cache;
        _cache.AddRef();
        _position = initialPosition;
    }

    public Task WarmInitialSlicesAsync(int count, CancellationToken ct) =>
        _cache.WarmInitialSlicesAsync(count, ct);

    public bool CanRead => !_disposed;
    public bool CanWrite => false;
    public ulong Position => _position;

    public ulong Size
    {
        get => (ulong)_cache.Plan.TotalVirtualSizeBytes;
        set => throw new NotSupportedException();
    }

    public void Seek(ulong position)
    {
        _position = Math.Min(position, (ulong)_cache.Plan.TotalVirtualSizeBytes);
    }

    public IRandomAccessStream CloneStream() => new CloudVirtualKeyframeStream(_cache, _position);

    public IInputStream GetInputStreamAt(ulong position) =>
        new CloudVirtualKeyframeStream(_cache, Math.Min(position, (ulong)_cache.Plan.TotalVirtualSizeBytes));

    public IOutputStream GetOutputStreamAt(ulong position) => throw new NotSupportedException();

    public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(
        IBuffer buffer,
        uint count,
        InputStreamOptions options)
    {
        return AsyncInfo.Run<IBuffer, uint>(async (ct, progress) =>
        {
            long totalLen = _cache.Plan.TotalVirtualSizeBytes;
            if (_disposed || count == 0 || _position >= (ulong)totalLen)
            {
                buffer.Length = 0;
                return buffer;
            }

            int maxToRead = (int)Math.Min(Math.Min(count, buffer.Capacity > 0 ? buffer.Capacity : count), (ulong)totalLen - _position);
            using var destStream = buffer.AsStream();
            destStream.Position = 0;
            int totalCopied = 0;

            byte[] hdr = _cache.Plan.HeaderWithMdatBoxHeader;

            while (totalCopied < maxToRead)
            {
                ct.ThrowIfCancellationRequested();
                long absOffset = (long)_position + totalCopied;

                if (absOffset < hdr.Length)
                {
                    int hdrCopy = (int)Math.Min(maxToRead - totalCopied, hdr.Length - absOffset);
                    destStream.Write(hdr, (int)absOffset, hdrCopy);
                    totalCopied += hdrCopy;
                    progress.Report((uint)totalCopied);
                    continue;
                }

                var (sliceBytes, offsetInSlice) = await _cache.ReadAtMdatPayloadOffsetAsync(absOffset, ct).ConfigureAwait(false);
                int avail = sliceBytes.Length - offsetInSlice;
                if (avail <= 0) break;

                int copyLen = Math.Min(maxToRead - totalCopied, avail);
                destStream.Write(sliceBytes, offsetInSlice, copyLen);
                totalCopied += copyLen;
                progress.Report((uint)totalCopied);
            }

            buffer.Length = (uint)totalCopied;
            _position += (ulong)totalCopied;
            return buffer;
        });
    }

    public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer) => throw new NotSupportedException();
    public IAsyncOperation<bool> FlushAsync() => AsyncInfo.Run(_ => Task.FromResult(true));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cache.Release();
    }

    private sealed class SharedKeyframeCache
    {
        private const int MaxCachedSlices = 24;
        private const int PrefetchSlicesAhead = 5;

        private readonly CloudStreamService _streamService;
        private readonly GoogleAccountProfile _account;
        private readonly string _driveFileId;
        private readonly object _lock = new();
        private readonly Dictionary<int, Task<byte[]>> _sliceTasks = new();
        private readonly LinkedList<int> _lru = new();
        private readonly CancellationTokenSource _lifetimeCts = new();
        private int _refCount = 1;

        public VirtualKeyframeMp4Plan Plan { get; }

        public SharedKeyframeCache(
            CloudStreamService streamService,
            GoogleAccountProfile account,
            string driveFileId,
            VirtualKeyframeMp4Plan plan)
        {
            _streamService = streamService;
            _account = account;
            _driveFileId = driveFileId;
            Plan = plan;
        }

        public void AddRef() => Interlocked.Increment(ref _refCount);

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) <= 0)
            {
                _lifetimeCts.Cancel();
                lock (_lock)
                {
                    _sliceTasks.Clear();
                    _lru.Clear();
                }
                _lifetimeCts.Dispose();
            }
        }

        public async Task WarmInitialSlicesAsync(int count, CancellationToken ct)
        {
            int n = Math.Min(count, Plan.Slices.Count);
            var tasks = new List<Task<byte[]>>(n);
            for (int i = 0; i < n; i++)
            {
                tasks.Add(GetOrFetchSlice(i));
            }
            await Task.WhenAll(tasks).WaitAsync(ct).ConfigureAwait(false);
        }

        public async Task<(byte[] SliceBytes, int OffsetInSlice)> ReadAtMdatPayloadOffsetAsync(long virtualOffset, CancellationToken ct)
        {
            int sliceIdx = FindSliceIndex(virtualOffset);
            if (sliceIdx < 0 || sliceIdx >= Plan.Slices.Count)
            {
                return ([], 0);
            }

            var slice = Plan.Slices[sliceIdx];
            int offsetInSlice = (int)(virtualOffset - slice.VirtualMdatOffset);

            var currentTask = GetOrFetchSlice(sliceIdx);
            for (int ahead = 1; ahead <= PrefetchSlicesAhead; ahead++)
            {
                int next = sliceIdx + ahead;
                if (next >= Plan.Slices.Count) break;
                _ = GetOrFetchSlice(next);
            }

            byte[] data = await currentTask.WaitAsync(ct).ConfigureAwait(false);
            return (data, Math.Clamp(offsetInSlice, 0, data.Length));
        }

        private int FindSliceIndex(long virtualOffset)
        {
            var slices = Plan.Slices;
            int lo = 0, hi = slices.Count - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                var s = slices[mid];
                if (virtualOffset < s.VirtualMdatOffset)
                {
                    hi = mid - 1;
                }
                else if (virtualOffset >= s.VirtualMdatOffset + s.ByteLength)
                {
                    lo = mid + 1;
                }
                else
                {
                    return mid;
                }
            }
            return -1;
        }

        private Task<byte[]> GetOrFetchSlice(int sliceIdx)
        {
            lock (_lock)
            {
                if (_sliceTasks.TryGetValue(sliceIdx, out var existing))
                {
                    if (!existing.IsFaulted && !existing.IsCanceled)
                    {
                        _lru.Remove(sliceIdx);
                        _lru.AddFirst(sliceIdx);
                        return existing;
                    }
                    _sliceTasks.Remove(sliceIdx);
                }

                var s = Plan.Slices[sliceIdx];
                var task = Task.Run(
                    () => _streamService.DownloadByteRangeAsync(
                        _account,
                        _driveFileId,
                        s.CloudOffset,
                        s.CloudOffset + s.ByteLength - 1,
                        _lifetimeCts.Token),
                    _lifetimeCts.Token);

                _sliceTasks[sliceIdx] = task;
                _lru.Remove(sliceIdx);
                _lru.AddFirst(sliceIdx);

                while (_sliceTasks.Count > MaxCachedSlices && _lru.Last is { } last)
                {
                    if (last.Value == sliceIdx) break;
                    int victim = last.Value;
                    _lru.RemoveLast();
                    _sliceTasks.Remove(victim);
                }

                return task;
            }
        }
    }
}
