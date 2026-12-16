using System.Globalization;
using SkyVault.Core.Data;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed partial class GoogleDriveSyncService
{
    public const int ResumableChunkSizeBytes = 10 * 1024 * 1024; // 10 MB (multiple of 256 KB)
    private const string FolderMimeType = "application/vnd.google-apps.folder";

    private readonly SkyVaultDatabase _database;
    private readonly GoogleAuthService _authService;
    private readonly DriveResumableUploadEngine _uploadEngine;
    private readonly string _thumbnailCacheDir;
    private readonly SemaphoreSlim _folderLock = new(1, 1);
    private readonly Dictionary<string, string> _folderIdCache = new(StringComparer.Ordinal);
    private static readonly HttpClient SharedHttpClient = new() { Timeout = TimeSpan.FromMinutes(10) };

    public GoogleDriveSyncService(
        SkyVaultDatabase database,
        GoogleAuthService authService,
        string? customThumbnailCacheDir = null)
    {
        _database = database;
        _authService = authService;
        _uploadEngine = new DriveResumableUploadEngine(database);
        _thumbnailCacheDir = customThumbnailCacheDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkyVault",
            "Thumbnails");
        Directory.CreateDirectory(_thumbnailCacheDir);
    }

    public static (string YearFolder, string DateSessionFolder) BuildTargetSubfolderSegments(
        DateTime captureTimeLocal,
        string? sessionLabel)
    {
        string year = captureTimeLocal.ToString("yyyy", CultureInfo.InvariantCulture);
        string date = captureTimeLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        if (string.IsNullOrWhiteSpace(sessionLabel))
        {
            return (year, date);
        }

        string cleanedLabel = SanitizeFolderSegment(sessionLabel.Trim());
        return string.IsNullOrWhiteSpace(cleanedLabel)
            ? (year, date)
            : (year, $"{date} - {cleanedLabel}");
    }

    public async Task<List<(string FolderId, string Name)>> ListTopLevelFoldersAsync(
        string accountId,
        CancellationToken cancellationToken = default)
    {
        var (service, _) = await _authService.CreateDriveClientAsync(accountId, cancellationToken);
        using (service)
        {
            var req = service.Files.List();
            req.Q = $"mimeType = '{FolderMimeType}' and 'root' in parents and trashed = false";
            req.Fields = "files(id, name)";
            req.OrderBy = "name";
            req.PageSize = 100;
            var res = await req.ExecuteAsync(cancellationToken);
            return res.Files?.Select(f => (f.Id, f.Name)).ToList() ?? [];
        }
    }

    public async Task<CloudIndexSyncResult> SyncAccountCloudIndexAsync(
        GoogleAccountProfile account,
        IProgress<string>? statusProgress = null,
        CancellationToken cancellationToken = default)
    {
        string accountId = account.AccountId;
        string email = account.Email;
        string displayName = account.DisplayName;
        string authProvider = account.AuthProvider;
        string rootFolderId = account.RootFolderId;
        string rootFolderName = account.RootFolderName;
        string? changePageToken = account.ChangePageToken;
        bool isActiveTarget = account.IsActiveUploadTarget;

        var (service, credential) = await _authService.CreateDriveClientAsync(accountId, cancellationToken).ConfigureAwait(false);
        using (service)
        {
            var syncRes = await _uploadEngine.SyncCloudCatalogDirectAsync(
                accountId,
                email,
                displayName,
                rootFolderId,
                rootFolderName,
                async (_, ct) => await credential.GetAccessTokenForRequestAsync(cancellationToken: ct).ConfigureAwait(false),
                statusProgress,
                cancellationToken).ConfigureAwait(false);

            var detachedProfile = new GoogleAccountProfile
            {
                AccountId = accountId,
                Email = syncRes.ResolvedEmail,
                DisplayName = syncRes.ResolvedDisplayName,
                AuthProvider = authProvider,
                QuotaUsedBytes = syncRes.QuotaUsedBytes >= 0 ? syncRes.QuotaUsedBytes : account.QuotaUsedBytes,
                QuotaTotalBytes = syncRes.QuotaTotalBytes >= 0 ? syncRes.QuotaTotalBytes : account.QuotaTotalBytes,
                RootFolderId = syncRes.RootFolderId,
                RootFolderName = rootFolderName,
                ChangePageToken = changePageToken,
                IndexedClipCount = syncRes.IndexedClipCount,
                LastSyncedUtc = syncRes.SyncedUtc,
                IsActiveUploadTarget = isActiveTarget
            };
            await _database.UpsertAccountAsync(detachedProfile).ConfigureAwait(false);
            return syncRes;
        }
    }

    public async Task<(bool Succeeded, int WrittenChunkCount)> UpdateFileLabelPropertiesAsync(
        string accountId,
        string driveFileId,
        bool isFavorite,
        IReadOnlyList<string> tags,
        DateTime updatedUtc,
        int previousCloudTagChunks,
        string? fileName = null,
        CancellationToken cancellationToken = default)
    {
        var (service, credential) = await _authService.CreateDriveClientAsync(accountId, cancellationToken).ConfigureAwait(false);
        using (service)
        {
            return await _uploadEngine.UpdateFileLabelPropertiesAsync(
                driveFileId,
                isFavorite,
                tags,
                updatedUtc,
                previousCloudTagChunks,
                async (_, ct) => await credential.GetAccessTokenForRequestAsync(cancellationToken: ct).ConfigureAwait(false),
                fileName,
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> SyncAccountCloudLabelsAsync(
        GoogleAccountProfile account,
        CancellationToken cancellationToken = default)
    {
        var (service, credential) = await _authService.CreateDriveClientAsync(account.AccountId, cancellationToken).ConfigureAwait(false);
        using (service)
        {
            return await _uploadEngine.PullAccountCloudLabelsDirectAsync(
                account.AccountId,
                async (_, ct) => await credential.GetAccessTokenForRequestAsync(cancellationToken: ct).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<CloudFileRecord> UploadJobResumableAsync(
        UploadExecutionInput input,
        Func<long> bandwidthLimitBytesProvider,
        Action<TransferProgressSnapshot>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        var (service, credential) = await _authService.CreateDriveClientAsync(input.TargetAccountId, cancellationToken).ConfigureAwait(false);
        using (service)
        {
            return await _uploadEngine.ExecuteResumableUploadAsync(
                input,
                async (_, ct) => await credential.GetAccessTokenForRequestAsync(cancellationToken: ct).ConfigureAwait(false),
                bandwidthLimitBytesProvider,
                onProgress,
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> VerifyFileLiveOnDriveAsync(
        string accountId,
        string driveFileId,
        long expectedSizeBytes,
        string expectedMd5,
        CancellationToken cancellationToken = default)
    {
        var (service, _) = await _authService.CreateDriveClientAsync(accountId, cancellationToken);
        using (service)
        {
            try
            {
                var getReq = service.Files.Get(driveFileId);
                getReq.Fields = "id, size, md5Checksum, trashed";
                var f = await getReq.ExecuteAsync(cancellationToken);

                return f is not null &&
                       f.Trashed != true &&
                       f.Size == expectedSizeBytes &&
                       string.Equals(f.Md5Checksum, expectedMd5, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }

    private static string SanitizeFolderSegment(string raw)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            raw = raw.Replace(c, ' ');
        }
        return string.Join(' ', raw.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
