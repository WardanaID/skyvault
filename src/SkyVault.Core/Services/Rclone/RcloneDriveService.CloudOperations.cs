using System.Net.Http.Headers;
using System.Text.Json;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed partial class RcloneDriveService
{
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
        string? changeToken = account.ChangePageToken;
        bool isActive = account.IsActiveUploadTarget;

        var syncRes = await _uploadEngine.SyncCloudCatalogDirectAsync(
            accountId,
            email,
            displayName,
            rootFolderId,
            rootFolderName,
            (force, ct) => GetValidAccessTokenAsync(accountId, force, ct),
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
            ChangePageToken = changeToken,
            IndexedClipCount = syncRes.IndexedClipCount,
            LastSyncedUtc = syncRes.SyncedUtc,
            IsActiveUploadTarget = isActive
        };

        await _database.UpsertAccountAsync(detachedProfile).ConfigureAwait(false);
        return syncRes;
    }

    public Task<(bool Succeeded, int WrittenChunkCount)> UpdateFileLabelPropertiesAsync(
        string accountId,
        string driveFileId,
        bool isFavorite,
        IReadOnlyList<string> tags,
        DateTime updatedUtc,
        int previousCloudTagChunks,
        string? fileName = null,
        CancellationToken cancellationToken = default)
    {
        return _uploadEngine.UpdateFileLabelPropertiesAsync(
            driveFileId,
            isFavorite,
            tags,
            updatedUtc,
            previousCloudTagChunks,
            (force, ct) => GetValidAccessTokenAsync(accountId, force, ct),
            fileName,
            cancellationToken);
    }

    public Task<bool> SyncAccountCloudLabelsAsync(
        GoogleAccountProfile account,
        CancellationToken cancellationToken = default)
    {
        return _uploadEngine.PullAccountCloudLabelsDirectAsync(
            account.AccountId,
            (force, ct) => GetValidAccessTokenAsync(account.AccountId, force, ct),
            cancellationToken);
    }

    public Task<CloudFileRecord> UploadJobViaRcloneAsync(
        UploadExecutionInput input,
        long bandwidthLimitKbps,
        Action<TransferProgressSnapshot>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        return _uploadEngine.ExecuteResumableUploadAsync(
            input,
            (force, ct) => GetValidAccessTokenAsync(input.TargetAccountId, force, ct),
            () => bandwidthLimitKbps * 1024L,
            onProgress,
            cancellationToken);
    }

    public async Task<bool> VerifyCloudFileLiveViaRcloneAsync(
        GoogleAccountProfile account,
        string driveFileId,
        string relativeFolderPath,
        string fileName,
        long expectedSizeBytes,
        string expectedMd5,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (CloudStreamService.IsRealGoogleDriveFileId(driveFileId))
            {
                string url = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(driveFileId)}?fields=size,md5Checksum,trashed";
                using var resp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
                    token => new HttpRequestMessage(HttpMethod.Get, url)
                    {
                        Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                    },
                    (force, ct) => GetValidAccessTokenAsync(account.AccountId, force, ct),
                    null,
                    cancellationToken,
                    throwOnFinalFailure: false).ConfigureAwait(false);

                if (resp.IsSuccessStatusCode)
                {
                    string json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(json);
                    bool trashed = doc.RootElement.TryGetProperty("trashed", out var tEl) && tEl.ValueKind == JsonValueKind.True;
                    long sz = doc.RootElement.TryGetProperty("size", out var sEl) && long.TryParse(sEl.GetString(), out var sv) ? sv : -1;
                    string md5 = doc.RootElement.TryGetProperty("md5Checksum", out var mEl) ? mEl.GetString() ?? "" : "";
                    return !trashed && sz == expectedSizeBytes && string.Equals(md5, expectedMd5, StringComparison.OrdinalIgnoreCase);
                }
            }

            string rcloneExe = await EnsureRcloneExecutableAsync(cancellationToken).ConfigureAwait(false);
            string target = $"{account.AccountId}:{relativeFolderPath}/{fileName}";
            var (exit, lsJson, _) = await WithEphemeralConfigAsync(
                account.AccountId,
                syncBackUpdatedTokens: true,
                cfgPath => RunProcessCaptureAsync(
                    rcloneExe,
                    ["lsjson", target, "--hash", "--config", cfgPath],
                    cancellationToken)).ConfigureAwait(false);

            if (exit != 0 || string.IsNullOrWhiteSpace(lsJson)) return false;

            var list = ParseLsJsonRecords(lsJson, account.AccountId, account.Email, relativeFolderPath);
            return list.Count == 1 &&
                   list[0].SizeBytes == expectedSizeBytes &&
                   string.Equals(list[0].Md5Checksum, expectedMd5, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
