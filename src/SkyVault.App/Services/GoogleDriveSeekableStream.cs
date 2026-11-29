using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace SkyVault.App.Services;

/// <summary>
/// Seekable WinRT IRandomAccessStream over Google Drive HTTP Range requests with:
/// - Pinned Head (ftyp) and Tail (moov) blocks so seeking never evicts container metadata.
/// - Multi-lane parallel HTTP/2 sliding read-ahead prefetching to eliminate TTFB micro-stutters.
/// - Pre-buffer cushion &amp; live network throughput measurement for adaptive stream quality selection.
/// </summary>
public sealed class GoogleDriveSeekableStream : IRandomAccessStream
{
    private readonly SharedRangeCache _cache;
    private ulong _position;
    private bool _disposed;

    public GoogleDriveSeekableStream(
        CloudStreamService streamService,
        GoogleAccountProfile account,
        string driveFileId,
        long totalSizeBytes,
        int blockSizeBytes = 4 * 1024 * 1024,
        int maxCachedBlocks = 8,
        bool enableReadAhead = true,
        int prefetchAheadBlocks = 3)
    {
        _cache = new SharedRangeCache(
            streamService,
            account,
            driveFileId,
            Math.Max(1, totalSizeBytes),
            blockSizeBytes,
            maxCachedBlocks,
            enableReadAhead,
            prefetchAheadBlocks);
    }

    private GoogleDriveSeekableStream(SharedRangeCache sharedCache, ulong initialPosition)
    {
        _cache = sharedCache;
        _cache.AddRef();
        _position = initialPosition;
    }

    public double MeasuredThroughputBytesPerSec => _cache.MeasuredThroughputBytesPerSec;

    public Task PrebufferInitialAsync(long bytesToWarm, Action<int>? onPercent, CancellationToken ct) =>
        _cache.PrebufferInitialAsync(bytesToWarm, onPercent, ct);

    public bool CanRead => !_disposed;
    public bool CanWrite => false;

    public ulong Position => _position;

    public ulong Size
    {
        get => (ulong)_cache.TotalSize;
        set => throw new NotSupportedException();
    }

    public void Seek(ulong position)
    {
        _position = Math.Min(position, (ulong)_cache.TotalSize);
    }

    public IRandomAccessStream CloneStream()
    {
        return new GoogleDriveSeekableStream(_cache, _position);
    }

    public IInputStream GetInputStreamAt(ulong position)
    {
        return new GoogleDriveSeekableStream(_cache, Math.Min(position, (ulong)_cache.TotalSize));
    }

    public IOutputStream GetOutputStreamAt(ulong position) => throw new NotSupportedException();

    public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(
        IBuffer buffer,
        uint count,
        InputStreamOptions options)
    {
        return AsyncInfo.Run<IBuffer, uint>(async (ct, progress) =>
        {
            if (_disposed || count == 0 || _position >= (ulong)_cache.TotalSize)
            {
                buffer.Length = 0;
                return buffer;
            }

            int maxToRead = (int)Math.Min(Math.Min(count, buffer.Capacity > 0 ? buffer.Capacity : count), (ulong)_cache.TotalSize - _position);
            using var destStream = buffer.AsStream();
            destStream.Position = 0;
            int totalCopied = 0;

            while (totalCopied < maxToRead)
            {
                ct.ThrowIfCancellationRequested();
                long absOffset = (long)_position + totalCopied;
                var (blockData, offsetInBlock) = await _cache.GetBlockForOffsetAsync(absOffset, ct).ConfigureAwait(false);
                int availableInBlock = blockData.Length - offsetInBlock;
                if (availableInBlock <= 0) break;

                int copyLen = Math.Min(maxToRead - totalCopied, availableInBlock);
                destStream.Write(blockData, offsetInBlock, copyLen);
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

    private sealed class SharedRangeCache
    {
        private readonly CloudStreamService _streamService;
        private readonly GoogleAccountProfile _account;
        private readonly string _driveFileId;
        private readonly int _blockSize;
        private readonly int _maxBlocks;
        private readonly bool _readAhead;
        private readonly int _prefetchAheadBlocks;
        private readonly long _lastBlockIdx;

        private readonly object _lock = new();
        private readonly Dictionary<long, Task<byte[]>> _inflightAndCached = new();
        private readonly LinkedList<long> _lruOrder = new();
        private readonly CancellationTokenSource _lifetimeCts = new();
        private int _refCount = 1;
        private double _measuredBps;

        public long TotalSize { get; }
        public double MeasuredThroughputBytesPerSec => Volatile.Read(ref _measuredBps);

        public SharedRangeCache(
            CloudStreamService streamService,
            GoogleAccountProfile account,
            string driveFileId,
            long totalSize,
            int blockSize,
            int maxBlocks,
            bool readAhead,
            int prefetchAheadBlocks)
        {
            _streamService = streamService;
            _account = account;
            _driveFileId = driveFileId;
            TotalSize = totalSize;
            _blockSize = Math.Max(64 * 1024, blockSize);
            _maxBlocks = Math.Max(4, maxBlocks);
            _readAhead = readAhead;
            _prefetchAheadBlocks = Math.Clamp(prefetchAheadBlocks, 1, 6);
            _lastBlockIdx = Math.Max(0, (totalSize - 1) / _blockSize);
        }

        public void AddRef() => Interlocked.Increment(ref _refCount);

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) <= 0)
            {
                _lifetimeCts.Cancel();
                lock (_lock)
                {
                    _inflightAndCached.Clear();
                    _lruOrder.Clear();
                }
                _lifetimeCts.Dispose();
            }
        }

        public async Task PrebufferInitialAsync(long bytesToWarm, Action<int>? onPercent, CancellationToken ct)
        {
            long cappedBytes = Math.Min(TotalSize, Math.Max(_blockSize, bytesToWarm));
            int blocksNeeded = (int)Math.Clamp((cappedBytes + _blockSize - 1) / _blockSize, 1, _maxBlocks - 2);

            var tasks = new List<Task<byte[]>>(blocksNeeded + 1);
            // Also warm last block (tail moov) concurrently so Media Foundation opens instantaneously!
            if (_lastBlockIdx > 0)
            {
                tasks.Add(GetOrStartBlockFetch(_lastBlockIdx));
            }

            long swStart = Stopwatch.GetTimestamp();
            int completed = 0;
            int totalTargets = blocksNeeded + (tasks.Count > 0 ? 1 : 0);

            for (int b = 0; b < blocksNeeded; b++)
            {
                tasks.Add(GetOrStartBlockFetch(b));
            }

            foreach (var t in tasks)
            {
                await t.WaitAsync(ct).ConfigureAwait(false);
                completed++;
                onPercent?.Invoke((completed * 100) / Math.Max(1, totalTargets));
            }

            double elapsedSec = (Stopwatch.GetTimestamp() - swStart) / (double)Stopwatch.Frequency;
            long totalFetched = tasks.Sum(x => x.IsCompletedSuccessfully ? (long)x.Result.Length : 0L);
            if (elapsedSec > 0.03 && totalFetched > 0)
            {
                Volatile.Write(ref _measuredBps, totalFetched / elapsedSec);
            }
        }

        public async Task<(byte[] Block, int OffsetInBlock)> GetBlockForOffsetAsync(long offset, CancellationToken callerCt)
        {
            long blockIdx = offset / _blockSize;
            int offsetInBlock = (int)(offset % _blockSize);

            Task<byte[]> blockTask = GetOrStartBlockFetch(blockIdx);

            // Multi-lane parallel HTTP/2 read-ahead: keep the next N blocks continuously warming in parallel!
            if (_readAhead && blockIdx < _lastBlockIdx)
            {
                for (int ahead = 1; ahead <= _prefetchAheadBlocks; ahead++)
                {
                    long nextIdx = blockIdx + ahead;
                    if (nextIdx > _lastBlockIdx) break;
                    _ = GetOrStartBlockFetch(nextIdx);
                }
            }

            byte[] data = await blockTask.WaitAsync(callerCt).ConfigureAwait(false);
            return (data, offsetInBlock);
        }

        private Task<byte[]> GetOrStartBlockFetch(long blockIdx)
        {
            lock (_lock)
            {
                if (_inflightAndCached.TryGetValue(blockIdx, out var existing))
                {
                    if (!existing.IsFaulted && !existing.IsCanceled)
                    {
                        TouchLruUnsafe(blockIdx);
                        return existing;
                    }
                    _inflightAndCached.Remove(blockIdx);
                }

                long start = blockIdx * _blockSize;
                long end = Math.Min(TotalSize - 1, start + _blockSize - 1);

                var fetchTask = Task.Run(async () =>
                {
                    long t0 = Stopwatch.GetTimestamp();
                    byte[] bytes = await _streamService.DownloadByteRangeAsync(
                        _account,
                        _driveFileId,
                        start,
                        end,
                        _lifetimeCts.Token).ConfigureAwait(false);

                    double dt = (Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency;
                    if (dt > 0.02 && bytes.Length >= 128 * 1024)
                    {
                        double instant = bytes.Length / dt;
                        double prev = Volatile.Read(ref _measuredBps);
                        Volatile.Write(ref _measuredBps, prev <= 1.0 ? instant : (prev * 0.6) + (instant * 0.4));
                    }
                    return bytes;
                }, _lifetimeCts.Token);

                _inflightAndCached[blockIdx] = fetchTask;
                TouchLruUnsafe(blockIdx);
                EvictExcessUnsafe(blockIdx);
                return fetchTask;
            }
        }

        private void TouchLruUnsafe(long blockIdx)
        {
            _lruOrder.Remove(blockIdx);
            _lruOrder.AddFirst(blockIdx);
        }

        private void EvictExcessUnsafe(long protectedBlockIdx)
        {
            while (_inflightAndCached.Count > _maxBlocks)
            {
                // Pin block 0 (ftyp/header) and _lastBlockIdx (moov tail) so seeking never re-fetches metadata!
                LinkedListNode<long>? cursor = _lruOrder.Last;
                LinkedListNode<long>? victimNode = null;
                while (cursor is not null)
                {
                    long idx = cursor.Value;
                    if (idx != protectedBlockIdx && idx != 0 && idx != _lastBlockIdx)
                    {
                        victimNode = cursor;
                        break;
                    }
                    cursor = cursor.Previous;
                }

                if (victimNode is null) break;
                long victim = victimNode.Value;
                _lruOrder.Remove(victimNode);
                _inflightAndCached.Remove(victim);
            }
        }
    }
}
