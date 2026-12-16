using System.Net;
using SkyVault.Core.Data;

namespace SkyVault.Core.Services;

/// <summary>
/// Thread-safe, zero-UI-mutation Google Drive Resumable Streaming Upload &amp; Indexing Engine.
/// Uses Two-Phase Tail Commit: commits 99.9%+ of file bytes via HTTP 308 (256 KB-aligned bulk segments up to 64 MB)
/// so the final Files.Commit PUT sends &lt;= 256 KB — eliminating 90%-&gt;100% progress rollback loops and surviving
/// full 60+ second Google API per-minute rate-limit windows without failing.
/// </summary>
public sealed partial class DriveResumableUploadEngine
{
    public const int ResumableBlockUnitBytes = 256 * 1024; // 256 KB Google Scotty block alignment
    public const int BulkSegmentBytes = 64 * 1024 * 1024; // 64 MB bulk segment (256 * 256 KB)
    public const int SocketFrameBytes = 64 * 1024; // 64 KB unbuffered socket write granularity
    private const string FolderMimeType = "application/vnd.google-apps.folder";

    private static readonly HttpClient StreamingHttp = CreateStreamingHttpClient();

    private readonly SkyVaultDatabase _database;
    private readonly HttpClient _httpClient;
    private readonly Func<int, CancellationToken, Task> _delayAsync;
    private readonly SemaphoreSlim _folderCacheLock = new(1, 1);
    private readonly Dictionary<string, string> _folderIdCache = new(StringComparer.Ordinal);

    public DriveResumableUploadEngine(
        SkyVaultDatabase database,
        HttpMessageHandler? httpMessageHandler = null,
        Func<int, CancellationToken, Task>? delayAsync = null)
    {
        _database = database;
        _httpClient = httpMessageHandler is not null
            ? new HttpClient(httpMessageHandler) { Timeout = Timeout.InfiniteTimeSpan }
            : StreamingHttp;
        _delayAsync = delayAsync ?? (static (ms, ct) => Task.Delay(ms, ct));
    }

    private static HttpClient CreateStreamingHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            EnableMultipleHttp2Connections = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    /// <summary>
    /// Computes the next resumable PUT segment length using Two-Phase Tail Commit:
    /// Whenever remaining &gt; 256 KB, sends at most BulkSegmentBytes aligned to 256 KB while strictly reserving
    /// a tiny &lt;= 256 KB tail for the final Files.Commit PUT.
    /// </summary>
    public static (long SegmentLength, bool IsFinalCommitTail) ComputeNextSegmentPlan(long position, long totalSize)
    {
        long remaining = totalSize - position;
        if (remaining <= 0) return (0, true);

        if (remaining <= ResumableBlockUnitBytes)
        {
            return (remaining, true);
        }

        long preCommitBlocks = (remaining - 1) / ResumableBlockUnitBytes; // >= 1
        long maxPreCommitBytes = preCommitBlocks * (long)ResumableBlockUnitBytes;
        long chosen = Math.Min(BulkSegmentBytes, maxPreCommitBytes);
        return (chosen, false);
    }

    private static double? ComputeEtaSeconds(long remainingBytes, double speedBytesPerSec)
    {
        if (remainingBytes <= 0) return 0;
        if (speedBytesPerSec < 1024) return null;
        return remainingBytes / speedBytesPerSec;
    }

    public static string GetMimeTypeForExtension(string ext) => ext.ToLowerInvariant() switch
    {
        ".mp4" => "video/mp4",
        ".mov" => "video/quicktime",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".dng" => "image/x-adobe-dng",
        ".srt" => "application/x-subrip",
        _ => "application/octet-stream"
    };
}
