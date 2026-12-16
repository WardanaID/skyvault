using System.Net;
using System.Reflection;
using System.Text.Json;

namespace SkyVault.Core.Services;

/// <summary>
/// Self-contained GitHub Releases auto-updater & changelog manager for SkyVault.
/// - Queries public GitHub Releases API (WardanaID/skyvault) without requiring user tokens.
/// - Streams installer download with live throughput telemetry.
/// - Strictly enforces HTTPS + Windows PE MZ signature + cryptographic SHA-256 integrity against SHA256SUMS.txt (fail-closed).
/// - Launches a visible branded progress window to apply Inno Setup updates and relaunch SkyVault.
/// - Tracks post-update receipts & merged local/remote release changelogs.
/// </summary>
public sealed partial class AppUpdateService
{
    public const string DefaultRepoOwner = "WardanaID";
    public const string DefaultRepoName = "skyvault";
    private const string EmbeddedChangelogResourceName = "SkyVault.Core.CHANGELOG.md";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly HttpClient UpdateHttp = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(12)
    })
    {
        Timeout = TimeSpan.FromMinutes(15)
    };

    private readonly string _repoOwner;
    private readonly string _repoName;
    private readonly string _updatesStagingDir;
    private readonly string _appStateDir;
    private readonly HttpClient _httpClient;
    private IReadOnlyList<AppReleaseChangelogEntry>? _memoryChangelogCache;
    private DateTime _memoryChangelogCachedAtUtc = DateTime.MinValue;

    public AppUpdateService(
        string repoOwner = DefaultRepoOwner,
        string repoName = DefaultRepoName,
        string? customStateDir = null,
        string? customUpdatesStagingDir = null,
        HttpMessageHandler? httpMessageHandler = null)
    {
        _repoOwner = repoOwner;
        _repoName = repoName;
        _updatesStagingDir = customUpdatesStagingDir ?? Path.Combine(Path.GetTempPath(), "SkyVaultUpdates");
        _appStateDir = customStateDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkyVault");
        _httpClient = httpMessageHandler is not null
            ? new HttpClient(httpMessageHandler) { Timeout = TimeSpan.FromMinutes(15) }
            : UpdateHttp;
    }

    private string PendingUpdateReceiptPath => Path.Combine(_appStateDir, "pending_update.json");
    private string ChangelogCachePath => Path.Combine(_appStateDir, "changelog_cache.json");

    public static Version GetCurrentVersion()
    {
        var v = Assembly.GetEntryAssembly()?.GetName().Version
                ?? typeof(AppUpdateService).Assembly.GetName().Version
                ?? new Version(1, 0, 0);
        return new Version(
            Math.Max(0, v.Major),
            Math.Max(0, v.Minor),
            Math.Max(0, v.Build));
    }

    public static string GetCurrentVersionString()
    {
        var v = GetCurrentVersion();
        return $"{v.Major}.{v.Minor}.{v.Build}";
    }

    public static bool TryParseSemanticVersion(string? rawTagOrVersion, out Version parsed)
    {
        parsed = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(rawTagOrVersion)) return false;

        string cleaned = rawTagOrVersion.Trim();
        if (cleaned.StartsWith('v') || cleaned.StartsWith('V'))
        {
            cleaned = cleaned[1..];
        }

        int dashIdx = cleaned.IndexOf('-');
        if (dashIdx > 0)
        {
            cleaned = cleaned[..dashIdx];
        }

        int plusIdx = cleaned.IndexOf('+');
        if (plusIdx > 0)
        {
            cleaned = cleaned[..plusIdx];
        }

        var parts = cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts.Length > 4) return false;

        if (!int.TryParse(parts[0], out int major) || !int.TryParse(parts[1], out int minor))
        {
            return false;
        }

        int build = parts.Length >= 3 && int.TryParse(parts[2], out int b) ? b : 0;
        parsed = new Version(Math.Max(0, major), Math.Max(0, minor), Math.Max(0, build));
        return true;
    }
}
