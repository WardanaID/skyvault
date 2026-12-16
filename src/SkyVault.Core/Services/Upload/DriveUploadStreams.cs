using System.Diagnostics;

namespace SkyVault.Core.Services;

internal sealed class SlidingThroughputTracker
{
    private readonly object _sync = new();
    private readonly Queue<(long Tick, long Bytes)> _samples = new();
    private long _baselineBytes = -1;
    private long _warmupThresholdBytes;
    private double _smoothedBps;

    public void RecordAbsoluteBytes(long absoluteBytes)
    {
        long nowTicks = Stopwatch.GetTimestamp();
        lock (_sync)
        {
            if (_baselineBytes < 0)
            {
                _baselineBytes = absoluteBytes;
                _warmupThresholdBytes = absoluteBytes + (128 * 1024);
                _samples.Enqueue((nowTicks, absoluteBytes));
                return;
            }

            _samples.Enqueue((nowTicks, absoluteBytes));

            double maxWindowSec = 2.0;
            long minAllowedTick = nowTicks - (long)(maxWindowSec * Stopwatch.Frequency);
            while (_samples.Count > 2 && _samples.Peek().Tick < minAllowedTick)
            {
                _samples.Dequeue();
            }

            if (absoluteBytes <= _warmupThresholdBytes || _samples.Count < 2)
            {
                return;
            }

            var oldest = _samples.Peek();
            double dt = (nowTicks - oldest.Tick) / (double)Stopwatch.Frequency;
            long db = absoluteBytes - oldest.Bytes;

            if (dt >= 0.12 && db > 0)
            {
                double instant = db / dt;
                _smoothedBps = _smoothedBps <= 1.0
                    ? instant
                    : (_smoothedBps * 0.65) + (instant * 0.35);
            }
        }
    }

    public double GetCurrentSpeedBytesPerSec()
    {
        lock (_sync)
        {
            return _smoothedBps;
        }
    }
}

internal sealed class SubRangeFileStream : Stream
{
    private readonly Stream _inner;
    private readonly long _length;
    private long _bytesRead;

    public SubRangeFileStream(Stream inner, long startOffset, long length)
    {
        _inner = inner;
        _inner.Position = startOffset;
        _length = length;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position
    {
        get => _bytesRead;
        set => throw new NotSupportedException();
    }

    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count)
    {
        long remaining = _length - _bytesRead;
        if (remaining <= 0) return 0;
        int toRead = (int)Math.Min(count, remaining);
        int read = _inner.Read(buffer, offset, toRead);
        _bytesRead += read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        long remaining = _length - _bytesRead;
        if (remaining <= 0) return 0;
        int toRead = (int)Math.Min(buffer.Length, remaining);
        int read = await _inner.ReadAsync(buffer[..toRead], cancellationToken).ConfigureAwait(false);
        _bytesRead += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

internal sealed class LiveSocketProgressStream : Stream
{
    private readonly Stream _inner;
    private readonly Action<long> _onBytesAdvanced;
    private long _totalForwarded;
    private long _lastReportedTick;

    public LiveSocketProgressStream(Stream inner, Action<long> onBytesAdvanced)
    {
        _inner = inner;
        _onBytesAdvanced = onBytesAdvanced;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;
    public override long Position
    {
        get => _totalForwarded;
        set => throw new NotSupportedException();
    }

    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int n = _inner.Read(buffer, offset, count);
        if (n > 0) Advance(n);
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int n = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (n > 0) Advance(n);
        return n;
    }

    private void Advance(int count)
    {
        _totalForwarded += count;
        long now = Environment.TickCount64;
        if (now - _lastReportedTick >= 85 || _totalForwarded >= _inner.Length)
        {
            _lastReportedTick = now;
            _onBytesAdvanced(_totalForwarded);
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
