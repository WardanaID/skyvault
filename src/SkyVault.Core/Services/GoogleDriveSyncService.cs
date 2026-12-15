using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Google.Apis.Drive.v3;
using SkyVault.Core.Data;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed class GoogleDriveSyncService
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

    // Explorer operations for CustomOAuth accounts
    public async Task<List<DriveExplorerItem>> ListDirectoryByFolderIdAsync(
        string accountId,
        string folderId,
        string currentRelativePath,
        CancellationToken cancellationToken = default)
    {
        var (service, _) = await _authService.CreateDriveClientAsync(accountId, cancellationToken);
        using (service)
        {
            string targetParent = string.IsNullOrWhiteSpace(folderId) ? "root" : folderId;
            var req = service.Files.List();
            req.Q = $"'{targetParent}' in parents and trashed = false";
            req.Fields = "files(id, name, mimeType, size, md5Checksum, modifiedTime, webViewLink)";
            req.PageSize = 500;
            var res = await req.ExecuteAsync(cancellationToken);

            var list = new List<DriveExplorerItem>();
            if (res.Files is null) return list;

            foreach (var f in res.Files)
            {
                bool isDir = string.Equals(f.MimeType, FolderMimeType, StringComparison.OrdinalIgnoreCase);
                string rel = string.IsNullOrWhiteSpace(currentRelativePath) ? f.Name : $"{currentRelativePath}/{f.Name}";
                list.Add(new DriveExplorerItem
                {
                    Id = f.Id,
                    Name = f.Name,
                    RelativePath = rel,
                    IsDirectory = isDir,
                    SizeBytes = f.Size ?? 0,
                    MimeType = f.MimeType ?? string.Empty,
                    ModifiedLocal = (f.ModifiedTimeDateTimeOffset ?? DateTimeOffset.MinValue).LocalDateTime,
                    Md5Checksum = f.Md5Checksum ?? string.Empty,
                    WebViewLink = f.WebViewLink
                });
            }

            return list
                .OrderByDescending(i => i.IsDirectory)
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public async Task CreateFolderByIdAsync(string accountId, string parentFolderId, string name, CancellationToken ct = default)
    {
        var (service, _) = await _authService.CreateDriveClientAsync(accountId, ct);
        using (service)
        {
            var meta = new Google.Apis.Drive.v3.Data.File
            {
                Name = name.Trim(),
                MimeType = FolderMimeType,
                Parents = [string.IsNullOrWhiteSpace(parentFolderId) ? "root" : parentFolderId]
            };
            await service.Files.Create(meta).ExecuteAsync(ct);
        }
    }

    public async Task RenameEntryByIdAsync(string accountId, string fileId, string newName, CancellationToken ct = default)
    {
        var (service, _) = await _authService.CreateDriveClientAsync(accountId, ct);
        using (service)
        {
            var meta = new Google.Apis.Drive.v3.Data.File { Name = newName.Trim() };
            await service.Files.Update(meta, fileId).ExecuteAsync(ct);
        }
    }

    public async Task TrashEntryByIdAsync(string accountId, string fileId, CancellationToken ct = default)
    {
        var (service, _) = await _authService.CreateDriveClientAsync(accountId, ct);
        using (service)
        {
            var meta = new Google.Apis.Drive.v3.Data.File { Trashed = true };
            await service.Files.Update(meta, fileId).ExecuteAsync(ct);
        }
    }

    public async Task DownloadFileByIdAsync(string accountId, string fileId, string destFilePath, CancellationToken ct = default)
    {
        var (service, _) = await _authService.CreateDriveClientAsync(accountId, ct);
        using (service)
        {
            await using var fs = File.Create(destFilePath);
            await service.Files.Get(fileId).DownloadAsync(fs, ct);
        }
    }

    private async Task<string> EnsureChildFolderCachedAsync(
        DriveService service,
        string accountId,
        string parentFolderId,
        string folderName,
        CancellationToken cancellationToken)
    {
        string cacheKey = $"{accountId}::{parentFolderId}::{folderName}";
        await _folderLock.WaitAsync(cancellationToken);
        try
        {
            if (_folderIdCache.TryGetValue(cacheKey, out var cachedId))
            {
                return cachedId;
            }

            string escaped = folderName.Replace("'", "\\'");
            var listReq = service.Files.List();
            listReq.Q = $"mimeType = '{FolderMimeType}' and name = '{escaped}' and '{parentFolderId}' in parents and trashed = false";
            listReq.Fields = "files(id)";
            listReq.PageSize = 1;
            var res = await listReq.ExecuteAsync(cancellationToken);

            string folderId;
            if (res.Files is { Count: > 0 })
            {
                folderId = res.Files[0].Id;
            }
            else
            {
                var meta = new Google.Apis.Drive.v3.Data.File
                {
                    Name = folderName,
                    MimeType = FolderMimeType,
                    Parents = [parentFolderId]
                };
                var createReq = service.Files.Create(meta);
                createReq.Fields = "id";
                var created = await createReq.ExecuteAsync(cancellationToken);
                folderId = created.Id;
            }

            _folderIdCache[cacheKey] = folderId;
            return folderId;
        }
        finally
        {
            _folderLock.Release();
        }
    }

    private static async Task<string> InitiateResumableSessionAsync(
        string fileName,
        string mimeType,
        string parentFolderId,
        long totalBytes,
        string bearerToken,
        CancellationToken ct)
    {
        const string endpoint = "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&fields=id,name,size,md5Checksum,webViewLink";
        string bodyJson = JsonSerializer.Serialize(new
        {
            name = fileName,
            parents = new[] { parentFolderId }
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        req.Headers.Add("X-Upload-Content-Type", mimeType);
        req.Headers.Add("X-Upload-Content-Length", totalBytes.ToString(CultureInfo.InvariantCulture));

        using var resp = await SharedHttpClient.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        return resp.Headers.Location?.ToString()
               ?? throw new IOException("Server Google Drive tidak mengembalikan URI sesi Resumable Upload.");
    }

    private static async Task<long?> TryQueryCommittedBytesAsync(
        string sessionUri,
        long totalBytes,
        string bearerToken,
        CancellationToken ct)
    {
        try
        {
            using var content = new ByteArrayContent([]);
            content.Headers.ContentLength = 0;
            content.Headers.TryAddWithoutValidation("Content-Range", $"bytes */{totalBytes}");

            using var req = new HttpRequestMessage(HttpMethod.Put, sessionUri) { Content = content };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

            using var resp = await SharedHttpClient.SendAsync(req, ct);
            if ((int)resp.StatusCode == 308)
            {
                if (resp.Headers.TryGetValues("Range", out var values))
                {
                    var range = values.FirstOrDefault(); // e.g. "bytes=0-10485759"
                    if (!string.IsNullOrWhiteSpace(range) && range.Contains('-'))
                    {
                        var lastPart = range[(range.IndexOf('-') + 1)..];
                        if (long.TryParse(lastPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var upperInclusive))
                        {
                            return upperInclusive + 1;
                        }
                    }
                }
                return 0;
            }

            if (resp.StatusCode == HttpStatusCode.NotFound || resp.StatusCode == HttpStatusCode.Gone)
            {
                return null;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task UploadSmallSidecarAsync(
        DriveService service,
        string srtPath,
        string parentFolderId,
        CancellationToken ct)
    {
        string srtName = Path.GetFileName(srtPath);
        string escaped = srtName.Replace("'", "\\'");
        var check = service.Files.List();
        check.Q = $"name = '{escaped}' and '{parentFolderId}' in parents and trashed = false";
        check.Fields = "files(id)";
        var existing = await check.ExecuteAsync(ct);
        if (existing.Files is { Count: > 0 }) return;

        var meta = new Google.Apis.Drive.v3.Data.File
        {
            Name = srtName,
            Parents = [parentFolderId]
        };

        await using var stream = File.OpenRead(srtPath);
        var uploadReq = service.Files.Create(meta, stream, "application/x-subrip");
        uploadReq.Fields = "id";
        await uploadReq.UploadAsync(ct);
    }

    private async Task<string?> TryCacheThumbnailAsync(
        string driveFileId,
        string? thumbnailUrl,
        string? accessToken,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(thumbnailUrl)) return null;
        string dest = Path.Combine(_thumbnailCacheDir, $"{driveFileId}.jpg");
        if (File.Exists(dest)) return dest;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, thumbnailUrl);
            if (!string.IsNullOrWhiteSpace(accessToken))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            }
            using var resp = await SharedHttpClient.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length > 0)
            {
                await File.WriteAllBytesAsync(dest, bytes, ct);
                return dest;
            }
        }
        catch
        {
            // Non-fatal thumbnail fetch error
        }
        return null;
    }

    private static string GetMimeTypeForExtension(string ext) => ext.ToLowerInvariant() switch
    {
        ".mp4" => "video/mp4",
        ".mov" => "video/quicktime",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".dng" => "image/x-adobe-dng",
        ".srt" => "application/x-subrip",
        _ => "application/octet-stream"
    };

    private static string SanitizeFolderSegment(string raw)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            raw = raw.Replace(c, ' ');
        }
        return string.Join(' ', raw.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
