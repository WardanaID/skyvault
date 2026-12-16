using System.Net;
using System.Text;
using SkyVault.Core.Data;
using SkyVault.Core.Services;

namespace SkyVault.Tests;

public abstract class FaultInjectionTestBase : IDisposable
{
    protected readonly string _tempDir;
    protected readonly SkyVaultDatabase _db;

    protected FaultInjectionTestBase()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SkyVault_FaultTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _db = new SkyVaultDatabase(Path.Combine(_tempDir, "fault_test.db"));
    }

    protected static AppUpdateCheckResult BuildRelease(
        long sizeBytes,
        string? installerUrl = "https://github.com/WardanaID/skyvault/releases/download/v2.0.0/SkyVault-Setup-win-x64.exe",
        string? checksumUrl = "https://github.com/WardanaID/skyvault/releases/download/v2.0.0/SHA256SUMS.txt")
    {
        return new AppUpdateCheckResult(
            IsUpdateAvailable: true,
            CurrentVersion: "1.1.2",
            LatestVersion: "2.0.0",
            ReleaseTitle: "SkyVault v2.0.0",
            ReleaseNotes: "- Security hardening",
            HtmlReleaseUrl: "https://github.com/WardanaID/skyvault/releases/tag/v2.0.0",
            InstallerDownloadUrl: installerUrl,
            InstallerFileName: "SkyVault-Setup-win-x64.exe",
            InstallerSizeBytes: sizeBytes,
            PortableDownloadUrl: null,
            ChecksumsDownloadUrl: checksumUrl,
            PublishedAtUtc: DateTime.UtcNow,
            StatusMessage: "Update available");
    }

    protected static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }
}

internal sealed class FaultHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => responder(request, cancellationToken);
}

internal sealed class FaultingReadStream(byte[] data, int failAfterBytes) : Stream
{
    private int _pos;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => data.Length;
    public override long Position { get => _pos; set => throw new NotSupportedException(); }
    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_pos >= failAfterBytes)
        {
            throw new IOException("Simulated stream disconnect mid-download");
        }
        int toCopy = Math.Min(count, Math.Min(failAfterBytes - _pos, data.Length - _pos));
        Buffer.BlockCopy(data, _pos, buffer, offset, toCopy);
        _pos += toCopy;
        return toCopy;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_pos >= failAfterBytes)
        {
            throw new IOException("Simulated stream disconnect mid-download");
        }
        int toCopy = Math.Min(buffer.Length, Math.Min(failAfterBytes - _pos, data.Length - _pos));
        data.AsSpan(_pos, toCopy).CopyTo(buffer.Span);
        _pos += toCopy;
        return ValueTask.FromResult(toCopy);
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
