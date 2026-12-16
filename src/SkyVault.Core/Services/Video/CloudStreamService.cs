using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

/// <summary>
/// Provides authenticated HTTP Range byte streaming, high-DPI Google Drive thumbnail fetching,
/// and companion .SRT cloud retrieval for both CustomOAuth and Rclone accounts.
/// </summary>
public sealed partial class CloudStreamService
{
    private static readonly HttpClient MediaHttp = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        EnableMultipleHttp2Connections = true,
        ConnectTimeout = TimeSpan.FromSeconds(15)
    })
    {
        Timeout = TimeSpan.FromSeconds(90)
    };

    private readonly GoogleAuthService _authService;
    private readonly RcloneDriveService _rcloneService;
    private readonly string _cloudPreviewCacheDir;

    [GeneratedRegex(@"^(?:sv_)?\d{12,}_[0-9a-f]{32}$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex LegacySyntheticIdRegex();

    /// <summary>
    /// Validates whether an ID is a genuine Google Drive Base64Url file ID (which legitimately contains '-' and '_')
    /// vs a local synthetic placeholder ID ("localfallback:..." or legacy "{AccountId}_{GuidN}").
    /// </summary>
    public static bool IsRealGoogleDriveFileId(string? driveFileId)
    {
        if (string.IsNullOrWhiteSpace(driveFileId) || driveFileId.Length < 8) return false;
        if (driveFileId.Contains(':', StringComparison.Ordinal) || driveFileId.Contains('/', StringComparison.Ordinal)) return false;
        if (LegacySyntheticIdRegex().IsMatch(driveFileId)) return false;
        return true;
    }

    public CloudStreamService(
        GoogleAuthService authService,
        RcloneDriveService rcloneService,
        string? customCacheRoot = null)
    {
        _authService = authService;
        _rcloneService = rcloneService;
        string root = customCacheRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkyVault");
        _cloudPreviewCacheDir = Path.Combine(root, "CloudPreviewCache");
        Directory.CreateDirectory(_cloudPreviewCacheDir);
    }

    public async Task<string> GetAccessTokenAsync(
        GoogleAccountProfile account,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (account.IsRcloneProvider)
        {
            return await _rcloneService.GetValidAccessTokenAsync(account.AccountId, forceRefresh, ct).ConfigureAwait(false);
        }

        var (service, credential) = await _authService.CreateDriveClientAsync(account.AccountId, ct).ConfigureAwait(false);
        using (service)
        {
            if (forceRefresh)
            {
                await credential.RefreshTokenAsync(ct).ConfigureAwait(false);
            }
            return await credential.GetAccessTokenForRequestAsync(cancellationToken: ct).ConfigureAwait(false);
        }
    }

    public async Task<byte[]> DownloadByteRangeAsync(
        GoogleAccountProfile account,
        string driveFileId,
        long startInclusive,
        long endInclusive,
        CancellationToken ct = default)
    {
        string url = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(driveFileId)}?alt=media";

        using var resp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
            token =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Headers.Range = new RangeHeaderValue(startInclusive, endInclusive);
                return req;
            },
            (force, tokenCt) => GetAccessTokenAsync(account, force, tokenCt),
            null,
            ct,
            fileName: driveFileId,
            operationLabel: $"StreamRange {startInclusive}-{endInclusive}").ConfigureAwait(false);

        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }
}
