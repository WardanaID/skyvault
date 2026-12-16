using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed partial class DriveResumableUploadEngine
{
    public async Task<CloudIndexSyncResult> SyncCloudCatalogDirectAsync(
        string accountId,
        string currentEmail,
        string currentDisplayName,
        string currentRootFolderId,
        string rootFolderName,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        statusProgress?.Report(LocalizationService.Instance["EngineCheckingProfileQuota"]);
        var (permId, email, displayName, quotaUsed, quotaTotal) =
            await FetchUserAboutWithRetryAsync(accessTokenProvider, ct, fallbackEmail: currentEmail).ConfigureAwait(false);
        _ = permId;

        string resolvedEmail = !string.IsNullOrWhiteSpace(email) && !email.StartsWith("drive_", StringComparison.OrdinalIgnoreCase)
            ? email
            : currentEmail;
        string resolvedDisplay = !string.IsNullOrWhiteSpace(displayName) && displayName != "Google Drive"
            ? displayName
            : currentDisplayName;

        string rootId = await EnsureRootFolderIdAsync(
            accountId,
            currentRootFolderId,
            rootFolderName,
            null,
            accessTokenProvider,
            msg => statusProgress?.Report(msg),
            ct).ConfigureAwait(false);

        var discoveredFiles = new List<CloudFileRecord>();
        var discoveredLabels = new List<CloudFileLabelMetadata>();
        var srtKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folderQueue = new Queue<(string FolderId, string RelPath)>();
        var queuedRootIds = new HashSet<string>(StringComparer.Ordinal) { rootId };
        folderQueue.Enqueue((rootId, rootFolderName));

        // Also scan any duplicate non-trashed folders with the same rootFolderName in 'root' so zero previously uploaded clips are ever missed!
        try
        {
            string escapedRoot = rootFolderName.Replace("\\", "\\\\").Replace("'", "\\'");
            string dupQ = Uri.EscapeDataString($"mimeType = '{FolderMimeType}' and name = '{escapedRoot}' and 'root' in parents and trashed = false");
            string dupUrl = $"https://www.googleapis.com/drive/v3/files?q={dupQ}&fields=files(id)&pageSize=20";
            using var dupResp = await SendDriveApiInstanceAsync(
                token => new HttpRequestMessage(HttpMethod.Get, dupUrl)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                accessTokenProvider,
                null,
                ct,
                throwOnFinalFailure: false,
                operationLabel: "FindAllMatchingRootFolders").ConfigureAwait(false);

            if (dupResp.IsSuccessStatusCode)
            {
                string dupJson = await dupResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var dupDoc = JsonDocument.Parse(dupJson);
                if (dupDoc.RootElement.TryGetProperty("files", out var fArr) && fArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in fArr.EnumerateArray())
                    {
                        if (f.TryGetProperty("id", out var idProp) &&
                            !string.IsNullOrWhiteSpace(idProp.GetString()) &&
                            queuedRootIds.Add(idProp.GetString()!))
                        {
                            folderQueue.Enqueue((idProp.GetString()!, rootFolderName));
                        }
                    }
                }
            }
        }
        catch
        {
        }

        while (folderQueue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (folderId, relPath) = folderQueue.Dequeue();
            statusProgress?.Report(LocalizationService.Instance.Format("EngineIndexingPathFormat", resolvedEmail, relPath));

            string? pageToken = null;
            do
            {
                string q = Uri.EscapeDataString($"'{folderId}' in parents and trashed = false");
                string fields = Uri.EscapeDataString("nextPageToken,files(id,name,mimeType,size,md5Checksum,createdTime,modifiedTime,appProperties,properties,webViewLink,trashed,videoMediaMetadata(width,height,durationMillis),imageMediaMetadata(width,height,time))");
                string url = $"https://www.googleapis.com/drive/v3/files?q={q}&fields={fields}&pageSize=1000" +
                             (string.IsNullOrEmpty(pageToken) ? string.Empty : $"&pageToken={Uri.EscapeDataString(pageToken)}");

                using var resp = await SendDriveApiInstanceAsync(
                    token => new HttpRequestMessage(HttpMethod.Get, url)
                    {
                        Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                    },
                    accessTokenProvider,
                    msg => statusProgress?.Report(msg),
                    ct,
                    operationLabel: $"ListFolder /{relPath}").ConfigureAwait(false);

                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);

                if (doc.RootElement.TryGetProperty("files", out var filesArr) && filesArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in filesArr.EnumerateArray())
                    {
                        string id = f.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                        string name = f.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                        string mime = f.TryGetProperty("mimeType", out var mEl) ? mEl.GetString() ?? "" : "";
                        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) continue;

                        if (string.Equals(mime, FolderMimeType, StringComparison.OrdinalIgnoreCase))
                        {
                            folderQueue.Enqueue((id, $"{relPath}/{name}"));
                            continue;
                        }

                        if (name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
                        {
                            srtKeys.Add($"{relPath}::{Path.GetFileNameWithoutExtension(name)}");
                            continue;
                        }

                        long size = f.TryGetProperty("size", out var sEl) && long.TryParse(sEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sv)
                            ? sv
                            : 0;
                        string md5 = f.TryGetProperty("md5Checksum", out var md5El) ? (md5El.GetString() ?? "").ToLowerInvariant() : "";
                        if (size <= 0 || string.IsNullOrWhiteSpace(md5)) continue;

                        DateTime captureUtc = FootageTimestampResolver.ResolveCloudFileJsonCaptureTimeUtc(f, name, relPath);

                        int width = 0, height = 0;
                        long durationMs = 0;
                        if (f.TryGetProperty("videoMediaMetadata", out var vm) && vm.ValueKind == JsonValueKind.Object)
                        {
                            if (vm.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var wv)) width = wv;
                            if (vm.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var hv)) height = hv;
                            if (vm.TryGetProperty("durationMillis", out var dEl) && long.TryParse(dEl.GetString(), out var dv)) durationMs = dv;
                        }
                        else if (f.TryGetProperty("imageMediaMetadata", out var im) && im.ValueKind == JsonValueKind.Object)
                        {
                            if (im.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var wv)) width = wv;
                            if (im.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var hv)) height = hv;
                        }

                        string? webLink = f.TryGetProperty("webViewLink", out var wlEl) ? wlEl.GetString() : $"https://drive.google.com/file/d/{id}/view";

                        discoveredFiles.Add(new CloudFileRecord
                        {
                            DriveFileId = id,
                            AccountId = accountId,
                            AccountEmail = resolvedEmail,
                            Name = name,
                            RelativeFolderPath = relPath,
                            MimeType = mime,
                            SizeBytes = size,
                            Md5Checksum = md5,
                            CaptureTimeUtc = captureUtc,
                            Width = width,
                            Height = height,
                            DurationMs = durationMs,
                            WebViewLink = webLink,
                            IsTrashed = false
                        });

                        discoveredLabels.Add(FootageLabelEngine.ParseCloudFileLabelMetadata(
                            f,
                            id,
                            accountId,
                            name,
                            size,
                            md5));
                    }
                }

                pageToken = doc.RootElement.TryGetProperty("nextPageToken", out var npEl) ? npEl.GetString() : null;
            } while (!string.IsNullOrWhiteSpace(pageToken));
        }

        foreach (var cf in discoveredFiles)
        {
            string baseName = Path.GetFileNameWithoutExtension(cf.Name);
            cf.HasCompanionSrt = srtKeys.Contains($"{cf.RelativeFolderPath}::{baseName}");
        }

        await _database.ReplaceAccountCloudFilesAsync(accountId, discoveredFiles).ConfigureAwait(false);

        try
        {
            await _database.ReconcileCloudLabelsBatchAsync(discoveredLabels).ConfigureAwait(false);
            await PushPendingLabelsForAccountDirectAsync(accountId, accessTokenProvider, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppDiagnosticsLogger.LogWarning("Labels", $"Rekonsiliasi label cloud tertunda saat indeks: {ex.Message}");
        }

        return new CloudIndexSyncResult(
            discoveredFiles.Count,
            quotaUsed,
            quotaTotal,
            rootId,
            resolvedEmail,
            resolvedDisplay,
            DateTime.UtcNow);
    }

    public static async Task<(string PermissionId, string Email, string DisplayName, long QuotaUsed, long QuotaTotal)> FetchUserAboutWithRetryAsync(
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        CancellationToken ct,
        string? fallbackEmail = null)
    {
        const string aboutUrl = "https://www.googleapis.com/drive/v3/about?fields=user(permissionId,emailAddress,displayName),storageQuota(limit,usage,usageInDrive,usageInDriveTrash)";
        using var resp = await SendDriveApiWithRetryAsync(
            token => new HttpRequestMessage(HttpMethod.Get, aboutUrl)
            {
                Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
            },
            accessTokenProvider,
            null,
            ct,
            throwOnFinalFailure: false,
            operationLabel: "GetAboutQuota").ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            string fallbackId = Guid.NewGuid().ToString("N")[..10];
            return (fallbackId, $"drive_{fallbackId}@google.com", "Google Drive", -1L, -1L);
        }

        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseUserAboutJson(json, fallbackEmail);
    }

    public static (string PermissionId, string Email, string DisplayName, long QuotaUsed, long QuotaTotal) ParseUserAboutJson(
        string json,
        string? fallbackEmail = null)
    {
        using var doc = JsonDocument.Parse(json);

        string permId = Guid.NewGuid().ToString("N")[..10];
        string email = string.Empty;
        string name = "Google Drive";
        long? rawLimit = null;
        long? rawUsage = null;
        long? rawUsageInDrive = null;

        if (doc.RootElement.TryGetProperty("user", out var uEl))
        {
            if (uEl.TryGetProperty("permissionId", out var pEl) && !string.IsNullOrWhiteSpace(pEl.GetString()))
                permId = pEl.GetString()!;
            if (uEl.TryGetProperty("emailAddress", out var eEl) && !string.IsNullOrWhiteSpace(eEl.GetString()))
                email = eEl.GetString()!;
            if (uEl.TryGetProperty("displayName", out var dEl) && !string.IsNullOrWhiteSpace(dEl.GetString()))
                name = dEl.GetString()!;
        }

        if (doc.RootElement.TryGetProperty("storageQuota", out var qEl))
        {
            if (qEl.TryGetProperty("limit", out var lmEl) && long.TryParse(lmEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var lv))
                rawLimit = lv;
            if (qEl.TryGetProperty("usage", out var usEl) && long.TryParse(usEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var uv))
                rawUsage = uv;
            if (qEl.TryGetProperty("usageInDrive", out var uidEl) && long.TryParse(uidEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var uidv))
                rawUsageInDrive = uidv;
        }

        string effectiveEmailForQuota = !string.IsNullOrWhiteSpace(email) ? email : (fallbackEmail ?? string.Empty);
        var (resolvedUsed, resolvedTotal) = GoogleAccountProfile.ResolveStorageQuota(
            effectiveEmailForQuota,
            rawLimit,
            rawUsage,
            rawUsageInDrive);

        return (permId, email, name, resolvedUsed, resolvedTotal);
    }

    private async Task<string> EnsureRootFolderIdAsync(
        string accountId,
        string existingRootFolderId,
        string rootFolderName,
        string? contextFileName,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        Action<string>? onRetryNote,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(existingRootFolderId) &&
            !existingRootFolderId.StartsWith("sv_", StringComparison.OrdinalIgnoreCase))
        {
            return existingRootFolderId;
        }

        string resolvedId = await EnsureChildFolderIdAsync(accountId, "root", rootFolderName, contextFileName, accessTokenProvider, onRetryNote, ct).ConfigureAwait(false);
        try
        {
            await _database.UpdateAccountRootFolderIdAsync(accountId, resolvedId).ConfigureAwait(false);
        }
        catch
        {
        }
        return resolvedId;
    }

    private async Task<string> EnsureChildFolderIdAsync(
        string accountId,
        string parentFolderId,
        string folderName,
        string? contextFileName,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        Action<string>? onRetryNote,
        CancellationToken ct)
    {
        string cacheKey = $"{accountId}::{parentFolderId}::{folderName}";
        await _folderCacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_folderIdCache.TryGetValue(cacheKey, out var cachedId))
            {
                return cachedId;
            }

            string escaped = folderName.Replace("\\", "\\\\").Replace("'", "\\'");
            string q = Uri.EscapeDataString($"mimeType = '{FolderMimeType}' and name = '{escaped}' and '{parentFolderId}' in parents and trashed = false");
            string listUrl = $"https://www.googleapis.com/drive/v3/files?q={q}&fields=files(id)&pageSize=1";

            using (var listResp = await SendDriveApiInstanceAsync(
                token => new HttpRequestMessage(HttpMethod.Get, listUrl)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                accessTokenProvider,
                onRetryNote,
                ct,
                fileName: contextFileName,
                operationLabel: $"EnsureFolder '{folderName}'").ConfigureAwait(false))
            {
                string listJson = await listResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var listDoc = JsonDocument.Parse(listJson);
                if (listDoc.RootElement.TryGetProperty("files", out var filesEl) &&
                    filesEl.ValueKind == JsonValueKind.Array &&
                    filesEl.GetArrayLength() > 0 &&
                    filesEl[0].TryGetProperty("id", out var foundIdEl) &&
                    !string.IsNullOrWhiteSpace(foundIdEl.GetString()))
                {
                    string existingId = foundIdEl.GetString()!;
                    _folderIdCache[cacheKey] = existingId;
                    return existingId;
                }
            }

            string createBody = JsonSerializer.Serialize(new
            {
                name = folderName,
                mimeType = FolderMimeType,
                parents = new[] { parentFolderId }
            });

            using var createResp = await SendDriveApiInstanceAsync(
                token => new HttpRequestMessage(HttpMethod.Post, "https://www.googleapis.com/drive/v3/files?fields=id")
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
                    Content = new StringContent(createBody, Encoding.UTF8, "application/json")
                },
                accessTokenProvider,
                onRetryNote,
                ct,
                fileName: contextFileName,
                operationLabel: $"CreateFolder '{folderName}'").ConfigureAwait(false);

            string createdJson = await createResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var createdDoc = JsonDocument.Parse(createdJson);
            string createdId = createdDoc.RootElement.GetProperty("id").GetString()
                               ?? throw new IOException($"Gagal membuat folder '{folderName}' di Google Drive.");

            _folderIdCache[cacheKey] = createdId;
            return createdId;
        }
        finally
        {
            _folderCacheLock.Release();
        }
    }
}
