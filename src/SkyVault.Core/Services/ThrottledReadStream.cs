using System.Diagnostics;

namespace SkyVault.Core.Services;

public sealed class ThrottledReadStream : Stream
{
    private readonly Stream _inner;
    private readonly Func<long> _maxBytesPerSecondProvider;
    private readonly bool _leaveOpen;
    private readonly Stopwatch _windowWatch = Stopwatch.StartNew();
    private long _bytesInCurrentWindow;

    private readonly Stopwatch _speedWatch = Stopwatch.StartNew();
    private long _bytesForSpeedSample;
    private double _measuredBytesPerSecond;

    public ThrottledReadStream(Stream inner, Func<long> maxBytesPerSecondProvider, bool leaveOpen = false)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _maxBytesPerSecondProvider = maxBytesPerSecondProvider ?? (() => 0);
        _leaveOpen = leaveOpen;
    }

    public double CurrentBytesPerSecond => Volatile.Read(ref _measuredBytesPerSecond);

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;

    public override long Position
    {
        get => _inner.Position;
        set => _inner.Position = value;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        long limit = _maxBytesPerSecondProvider();
        int maxSlice = buffer.Length;

        if (limit > 0)
        {
            // Keep slice granularity small enough for smooth pacing (max 64 KB or 1/10th of per-second limit)
            int sliceCap = (int)Math.Clamp(limit / 10, 4096, 65536);
            maxSlice = Math.Min(maxSlice, sliceCap);
        }

        int bytesRead = await _inner.ReadAsync(buffer[..maxSlice], cancellationToken).ConfigureAwait(false);
        if (bytesRead <= 0)
        {
            return 0;
        }

        UpdateThroughputSample(bytesRead);

        if (limit > 0)
        {
            _bytesInCurrentWindow += bytesRead;
            double expectedSeconds = (double)_bytesInCurrentWindow / limit;
            double elapsedSeconds = _windowWatch.Elapsed.TotalSeconds;

            if (expectedSeconds > elapsedSeconds)
            {
                var delay = TimeSpan.FromSeconds(expectedSeconds - elapsedSeconds);
                if (delay > TimeSpan.FromMilliseconds(5))
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }

            if (_windowWatch.ElapsedMilliseconds >= 1000)
            {
                _windowWatch.Restart();
                _bytesInCurrentWindow = 0;
            }
        }

        return bytesRead;
    }

    private void UpdateThroughputSample(int bytesRead)
    {
        _bytesForSpeedSample += bytesRead;
        double elapsed = _speedWatch.Elapsed.TotalSeconds;
        if (elapsed >= 0.25)
        {
            double instant = _bytesForSpeedSample / elapsed;
            double prev = Volatile.Read(ref _measuredBytesPerSecond);
            double smoothed = prev <= 0.1 ? instant : (prev * 0.6) + (instant * 0.4);
            Volatile.Write(ref _measuredBytesPerSecond, smoothed);
            _bytesForSpeedSample = 0;
            _speedWatch.Restart();
        }
    }

    public override void Flush() => _inner.Flush();
    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_leaveOpen)
        {
            _inner.Dispose();
        }
        base.Dispose(disposing);
    }
}
