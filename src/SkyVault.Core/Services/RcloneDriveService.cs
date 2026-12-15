using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SkyVault.Core.Data;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

/// <summary>
/// Zero-configuration Google Drive integration powered by embedded Rclone OAuth engine + Direct Native C# Streaming Upload.
/// Eliminates subprocess pipe deadlocks, avoids cross-thread ObservableObject mutations, caches Drive folder IDs,
/// and streams 64 KB socket frames with 100ms real-time telemetry.
/// </summary>
public sealed partial class RcloneDriveService
{
    private const string RcloneDownloadUrl = "https://downloads.rclone.org/rclone-current-windows-amd64.zip";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };

    private readonly SkyVaultDatabase _database;
    private readonly DriveResumableUploadEngine _uploadEngine;
    private readonly string _appDataRoot;
    private readonly string _encryptedConfigPath;
    private readonly string _legacyPlaintextConfigPath;
    private readonly object _configIoLock = new();
    private readonly SemaphoreSlim _provisionLock = new(1, 1);
    private readonly SemaphoreSlim _tokenRefreshLock = new(1, 1);

    [GeneratedRegex(@"--->\s*(?<json>\{[\s\S]*?\})\s*<---End paste", RegexOptions.Compiled)]
    private static partial Regex AuthorizeTokenBlockRegex();

    public RcloneDriveService(SkyVaultDatabase database, string? customAppDataRoot = null)
    {
        _database = database;
        _uploadEngine = new DriveResumableUploadEngine(database);
        _appDataRoot = customAppDataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkyVault");
        Directory.CreateDirectory(_appDataRoot);
        _encryptedConfigPath = Path.Combine(_appDataRoot, "rclone_vault.dpapi");
        _legacyPlaintextConfigPath = Path.Combine(_appDataRoot, "rclone_vault.conf");

        CleanupOrphanedEphemeralConfigs();
        MigrateLegacyPlaintextConfigIfPresent();
    }

    public string EncryptedVaultPath => _encryptedConfigPath;

    public async Task<string> EnsureRcloneExecutableAsync(CancellationToken cancellationToken = default)
    {
        string bundled = Path.Combine(AppContext.BaseDirectory, "Tools", "rclone.exe");
        if (File.Exists(bundled))
        {
            return bundled;
        }

        string localToolsDir = Path.Combine(_appDataRoot, "Tools");
        string localCached = Path.Combine(localToolsDir, "rclone.exe");
        if (File.Exists(localCached))
        {
            return localCached;
        }

        await _provisionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(localCached)) return localCached;

            Directory.CreateDirectory(localToolsDir);
            string tempZip = Path.Combine(localToolsDir, $"rclone_{Guid.NewGuid():N}.zip");
            string extractDir = Path.Combine(localToolsDir, $"extract_{Guid.NewGuid():N}");

            try
            {
                using var resp = await Http.GetAsync(RcloneDownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                await using (var fs = File.Create(tempZip))
                {
                    await resp.Content.CopyToAsync(fs, cancellationToken).ConfigureAwait(false);
                }

                ZipFile.ExtractToDirectory(tempZip, extractDir, overwriteFiles: true);
                var exe = Directory.GetFiles(extractDir, "rclone.exe", SearchOption.AllDirectories).FirstOrDefault()
                          ?? throw new FileNotFoundException("rclone.exe tidak ditemukan di dalam arsip resmi.");

                File.Copy(exe, localCached, overwrite: true);
                return localCached;
            }
            finally
            {
                try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
                try { if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true); } catch { }
            }
        }
        finally
        {
            _provisionLock.Release();
        }
    }

    public static string? ExtractTokenJsonFromAuthorizeOutput(string combinedOutput)
    {
        if (string.IsNullOrWhiteSpace(combinedOutput)) return null;
        var match = AuthorizeTokenBlockRegex().Match(combinedOutput);
        if (match.Success)
        {
            return match.Groups["json"].Value.Trim();
        }

        foreach (var line in combinedOutput.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('{') && trimmed.EndsWith('}') && trimmed.Contains("\"access_token\"", StringComparison.Ordinal))
            {
                return trimmed;
            }
        }
        return null;
    }

    /// <summary>
    /// Reads a valid Bearer access_token for the specified Rclone remote from rclone_vault.conf,
    /// refreshing automatically via rclone.exe when expired or forced.
    /// </summary>
    public async Task<string> GetValidAccessTokenAsync(
        string remoteName,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!forceRefresh && TryReadTokenFromVaultConfig(remoteName, out string freshEnoughToken, out DateTimeOffset expiry) &&
            !string.IsNullOrWhiteSpace(freshEnoughToken) &&
            expiry > DateTimeOffset.UtcNow.AddMinutes(3))
        {
            return freshEnoughToken;
        }

        await _tokenRefreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && TryReadTokenFromVaultConfig(remoteName, out string recheckedToken, out DateTimeOffset recheckedExpiry) &&
                !string.IsNullOrWhiteSpace(recheckedToken) &&
                recheckedExpiry > DateTimeOffset.UtcNow.AddMinutes(3))
            {
                return recheckedToken;
            }

            string rcloneExe = await EnsureRcloneExecutableAsync(cancellationToken).ConfigureAwait(false);
            using var refreshTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            refreshTimeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

            try
            {
                await WithEphemeralConfigAsync(
                    remoteName,
                    syncBackUpdatedTokens: true,
                    cfgPath => RunProcessCaptureAsync(
                        rcloneExe,
                        ["about", $"{remoteName}:", "--json", "--low-level-retries", "2", "--contimeout", "10s", "--config", cfgPath],
                        refreshTimeoutCts.Token)).ConfigureAwait(false);
            }
            catch
            {
                // Even if drive.googleapis.com returns 403 rateLimitExceeded, oauth2.googleapis.com/token refresh already succeeded and updated the ephemeral config!
            }

            if (TryReadTokenFromVaultConfig(remoteName, out string refreshedToken, out _) &&
                !string.IsNullOrWhiteSpace(refreshedToken))
            {
                return refreshedToken;
            }

            throw new InvalidOperationException(
                LocalizationService.Instance.IsIndonesian
                    ? $"Token akses untuk akun '{remoteName}' tidak ditemukan atau kedaluwarsa. Silakan tautkan ulang akun Google Drive."
                    : $"Access token for account '{remoteName}' is missing or expired. Please reconnect the Google Drive account.");
        }
        finally
        {
            _tokenRefreshLock.Release();
        }
    }

    internal bool TryReadTokenFromVaultConfig(string remoteName, out string accessToken, out DateTimeOffset expiryUtc)
    {
        accessToken = string.Empty;
        expiryUtc = DateTimeOffset.MinValue;

        string content = ReadDecryptedVaultConfigText();
        if (string.IsNullOrWhiteSpace(content)) return false;

        var sectionMatch = Regex.Match(
            content,
            $@"\[{Regex.Escape(remoteName)}\](?<body>[^\[]*)",
            RegexOptions.Multiline | RegexOptions.IgnoreCase);

        if (!sectionMatch.Success) return false;

        var tokenMatch = Regex.Match(sectionMatch.Groups["body"].Value, @"^\s*token\s*=\s*(?<json>\{[^\r\n]+\})", RegexOptions.Multiline);
        if (!tokenMatch.Success) return false;

        try
        {
            using var doc = JsonDocument.Parse(tokenMatch.Groups["json"].Value);
            if (doc.RootElement.TryGetProperty("access_token", out var atEl))
            {
                accessToken = atEl.GetString() ?? string.Empty;
            }
            if (doc.RootElement.TryGetProperty("expiry", out var expEl) &&
                DateTimeOffset.TryParse(expEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedExp))
            {
                expiryUtc = parsedExp.ToUniversalTime();
            }
            else
            {
                expiryUtc = DateTimeOffset.UtcNow.AddMinutes(30);
            }
            return !string.IsNullOrWhiteSpace(accessToken);
        }
        catch
        {
            return false;
        }
    }

    public async Task<GoogleAccountProfile> ConnectAccountOneClickAsync(
        string defaultRootFolderName = "SkyVault Drone Footage",
        CancellationToken cancellationToken = default)
    {
        string rcloneExe = await EnsureRcloneExecutableAsync(cancellationToken).ConfigureAwait(false);
        string? tokenJson = await RunAuthorizeImmediateCaptureAsync(rcloneExe, cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(tokenJson))
        {
            throw new InvalidOperationException(
                LocalizationService.Instance.IsIndonesian
                    ? "Otorisasi Google Drive dibatalkan atau gagal memperoleh token dari browser."
                    : "Google Drive authorization was cancelled or failed to retrieve token from browser.");
        }

        using var tokenDoc = JsonDocument.Parse(tokenJson);
        string accessToken = tokenDoc.RootElement.TryGetProperty("access_token", out var atEl)
            ? atEl.GetString() ?? string.Empty
            : string.Empty;

        var (permissionId, email, displayName, quotaUsed, quotaTotal) =
            await DriveResumableUploadEngine.FetchUserAboutWithRetryAsync(
                (_, _) => Task.FromResult(accessToken),
                cancellationToken).ConfigureAwait(false);

        string remoteName = BuildRemoteName(permissionId);
        WriteOrUpdateDriveRemoteInConfig(remoteName, tokenJson);

        var existingAccounts = await _database.GetAccountsAsync().ConfigureAwait(false);
        var existing = existingAccounts.FirstOrDefault(a =>
            a.AccountId == remoteName ||
            (!string.IsNullOrWhiteSpace(email) && !email.StartsWith("drive_", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase)));

        if (existing is not null && existing.AccountId != remoteName)
        {
            remoteName = existing.AccountId;
            WriteOrUpdateDriveRemoteInConfig(remoteName, tokenJson);
        }

        string finalEmail = !string.IsNullOrWhiteSpace(email) ? email : $"drive_{remoteName}@google.com";

        var profile = new GoogleAccountProfile
        {
            AccountId = remoteName,
            Email = finalEmail,
            DisplayName = displayName,
            AuthProvider = "Rclone",
            QuotaUsedBytes = Math.Max(0L, quotaUsed),
            QuotaTotalBytes = Math.Max(0L, quotaTotal),
            RootFolderId = existing?.RootFolderId ?? string.Empty,
            RootFolderName = existing?.RootFolderName ?? defaultRootFolderName,
            IndexedClipCount = existing?.IndexedClipCount ?? 0,
            IsActiveUploadTarget = existingAccounts.Count == 0 || (existing?.IsActiveUploadTarget ?? false)
        };

        await _database.UpsertAccountAsync(profile).ConfigureAwait(false);
        return profile;
    }

    public async Task<(bool Updated, string Email, string DisplayName, long QuotaUsed, long QuotaTotal)> TryHealAccountProfileAsync(
        GoogleAccountProfile accountSnapshot,
        CancellationToken ct = default)
    {
        if (!accountSnapshot.IsRcloneProvider) return (false, accountSnapshot.Email, accountSnapshot.DisplayName, accountSnapshot.QuotaUsedBytes, accountSnapshot.QuotaTotalBytes);

        try
        {
            var (_, email, displayName, used, total) = await DriveResumableUploadEngine.FetchUserAboutWithRetryAsync(
                (force, tokenCt) => GetValidAccessTokenAsync(accountSnapshot.AccountId, force, tokenCt),
                ct,
                fallbackEmail: accountSnapshot.Email).ConfigureAwait(false);

            string resolvedEmail = !string.IsNullOrWhiteSpace(email) && !email.StartsWith("drive_", StringComparison.OrdinalIgnoreCase)
                ? email
                : accountSnapshot.Email;
            string resolvedName = !string.IsNullOrWhiteSpace(displayName) && displayName != "Google Drive"
                ? displayName
                : accountSnapshot.DisplayName;
            long resolvedUsed = used >= 0 ? used : accountSnapshot.QuotaUsedBytes;
            long resolvedTotal = total >= 0 ? total : accountSnapshot.QuotaTotalBytes;

            if (resolvedEmail != accountSnapshot.Email ||
                resolvedName != accountSnapshot.DisplayName ||
                resolvedTotal != accountSnapshot.QuotaTotalBytes ||
                resolvedUsed != accountSnapshot.QuotaUsedBytes)
            {
                var detached = new GoogleAccountProfile
                {
                    AccountId = accountSnapshot.AccountId,
                    Email = resolvedEmail,
                    DisplayName = resolvedName,
                    AuthProvider = accountSnapshot.AuthProvider,
                    QuotaUsedBytes = resolvedUsed,
                    QuotaTotalBytes = resolvedTotal,
                    RootFolderId = accountSnapshot.RootFolderId,
                    RootFolderName = accountSnapshot.RootFolderName,
                    ChangePageToken = accountSnapshot.ChangePageToken,
                    LastSyncedUtc = accountSnapshot.LastSyncedUtc,
                    IndexedClipCount = accountSnapshot.IndexedClipCount,
                    IsActiveUploadTarget = accountSnapshot.IsActiveUploadTarget
                };
                await _database.UpsertAccountAsync(detached).ConfigureAwait(false);
                return (true, resolvedEmail, resolvedName, resolvedUsed, resolvedTotal);
            }
        }
        catch
        {
            // Ignore offline startup
        }

        return (false, accountSnapshot.Email, accountSnapshot.DisplayName, accountSnapshot.QuotaUsedBytes, accountSnapshot.QuotaTotalBytes);
    }

    private Task<string?> RunAuthorizeImmediateCaptureAsync(string rcloneExe, CancellationToken ct)
    {
        return WithEphemeralConfigAsync(
            scopeRemoteName: null,
            syncBackUpdatedTokens: false,
            async cfgPath =>
            {
                var psi = new ProcessStartInfo
                {
                    FileName = rcloneExe,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                psi.ArgumentList.Add("authorize");
                psi.ArgumentList.Add("drive");
                psi.ArgumentList.Add("--config");
                psi.ArgumentList.Add(cfgPath);

                using var proc = new Process { StartInfo = psi };
                try
                {
                    proc.Start();

                    using var reg = ct.Register(() =>
                    {
                        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    });

                    var captured = new StringBuilder();
                    var tcsToken = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

                    async Task PumpStreamAsync(StreamReader reader)
                    {
                        try
                        {
                            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                            {
                                lock (captured)
                                {
                                    captured.AppendLine(line);
                                    if (line.Contains("<---End paste", StringComparison.Ordinal) ||
                                        (line.TrimStart().StartsWith('{') && line.Contains("\"access_token\"", StringComparison.Ordinal)))
                                    {
                                        var found = ExtractTokenJsonFromAuthorizeOutput(captured.ToString());
                                        if (!string.IsNullOrWhiteSpace(found))
                                        {
                                            tcsToken.TrySetResult(found);
                                            return;
                                        }
                                    }
                                }
                            }
                        }
                        catch
                        {
                        }
                    }

                    Task pumpOut = PumpStreamAsync(proc.StandardOutput);
                    Task pumpErr = PumpStreamAsync(proc.StandardError);
                    Task exitTask = proc.WaitForExitAsync(ct);

                    await Task.WhenAny(tcsToken.Task, exitTask).ConfigureAwait(false);

                    if (tcsToken.Task.IsCompletedSuccessfully && !string.IsNullOrWhiteSpace(tcsToken.Task.Result))
                    {
                        await Task.Delay(120, CancellationToken.None).ConfigureAwait(false);
                        return tcsToken.Task.Result;
                    }

                    await Task.WhenAll(pumpOut, pumpErr).ConfigureAwait(false);
                    return ExtractTokenJsonFromAuthorizeOutput(captured.ToString());
                }
                finally
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                }
            });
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

    public static List<CloudFileRecord> ParseLsJsonRecords(
        string lsJsonOutput,
        string accountId,
        string accountEmail,
        string rootFolderName)
    {
        var results = new List<CloudFileRecord>();
        if (string.IsNullOrWhiteSpace(lsJsonOutput)) return results;

        using var doc = JsonDocument.Parse(lsJsonOutput);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return results;

        var srtKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rawEntries = new List<(string Id, string Name, string RelFolder, string MimeType, long Size, string Md5, DateTime ModUtc)>();

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            bool isDir = el.TryGetProperty("IsDir", out var dirProp) && dirProp.ValueKind == JsonValueKind.True;
            if (isDir) continue;

            string name = el.TryGetProperty("Name", out var nEl) ? nEl.GetString() ?? "" : "";
            string relPath = el.TryGetProperty("Path", out var pEl) ? pEl.GetString() ?? name : name;
            string parentRel = Path.GetDirectoryName(relPath)?.Replace('\\', '/') ?? string.Empty;
            string fullFolder = string.IsNullOrWhiteSpace(parentRel) ? rootFolderName : $"{rootFolderName}/{parentRel}";

            if (name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
            {
                srtKeys.Add($"{fullFolder}::{Path.GetFileNameWithoutExtension(name)}");
                continue;
            }

            long size = el.TryGetProperty("Size", out var sEl) && sEl.TryGetInt64(out var sv) ? sv : 0;
            if (size <= 0) continue;

            string md5 = ExtractMd5FromElement(el);
            if (string.IsNullOrWhiteSpace(md5)) continue;

            string id = el.TryGetProperty("ID", out var idEl) ? idEl.GetString() ?? $"{accountId}_{relPath}" : $"{accountId}_{relPath}";
            string mime = el.TryGetProperty("MimeType", out var mEl) ? mEl.GetString() ?? "" : "";
            DateTime modUtc = el.TryGetProperty("ModTime", out var mtEl) && DateTimeOffset.TryParse(mtEl.GetString(), out var dto)
                ? dto.UtcDateTime
                : DateTime.UtcNow;

            rawEntries.Add((id, name, fullFolder, mime, size, md5, modUtc));
        }

        foreach (var entry in rawEntries)
        {
            string baseName = Path.GetFileNameWithoutExtension(entry.Name);
            results.Add(new CloudFileRecord
            {
                DriveFileId = entry.Id,
                AccountId = accountId,
                AccountEmail = accountEmail,
                Name = entry.Name,
                RelativeFolderPath = entry.RelFolder,
                MimeType = entry.MimeType,
                SizeBytes = entry.Size,
                Md5Checksum = entry.Md5,
                CaptureTimeUtc = FootageTimestampResolver.ResolveCloudCaptureTimeUtc(
                    entry.Name,
                    entry.RelFolder,
                    appPropCaptureLocal: null,
                    appPropCaptureUtc: null,
                    exifImageTime: null,
                    driveModifiedUtc: entry.ModUtc,
                    driveCreatedUtc: null,
                    persistedCaptureUtc: null),
                WebViewLink = CloudStreamService.IsRealGoogleDriveFileId(entry.Id) ? $"https://drive.google.com/file/d/{entry.Id}/view" : null,
                HasCompanionSrt = srtKeys.Contains($"{entry.RelFolder}::{baseName}"),
                IsTrashed = false
            });
        }

        return results;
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

    // =========================================================================
    // GOOGLE DRIVE FILE EXPLORER OPERATIONS (BROWSE, MKDIR, RENAME, DELETE, DOWNLOAD, UPLOAD)
    // =========================================================================

    public async Task<List<DriveExplorerItem>> ListDirectoryAsync(
        GoogleAccountProfile account,
        string relativeFolderPath,
        CancellationToken cancellationToken = default)
    {
        string rcloneExe = await EnsureRcloneExecutableAsync(cancellationToken).ConfigureAwait(false);
        string cleanFolder = NormalizeDriveRelativePath(relativeFolderPath);
        string remoteTarget = string.IsNullOrEmpty(cleanFolder)
            ? $"{account.AccountId}:"
            : $"{account.AccountId}:{cleanFolder}";

        var (exit, json, err) = await WithEphemeralConfigAsync(
            account.AccountId,
            syncBackUpdatedTokens: true,
            cfgPath => RunProcessCaptureAsync(
                rcloneExe,
                ["lsjson", remoteTarget, "--hash", "--max-depth", "1", "--config", cfgPath],
                cancellationToken)).ConfigureAwait(false);

        if (exit != 0)
        {
            throw new IOException(
                LocalizationService.Instance.IsIndonesian
                    ? $"Gagal membuka folder Google Drive: {err}"
                    : $"Failed to open Google Drive folder: {err}");
        }

        var items = new List<DriveExplorerItem>();
        if (string.IsNullOrWhiteSpace(json)) return items;

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return items;

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            bool isDir = el.TryGetProperty("IsDir", out var dirEl) && dirEl.ValueKind == JsonValueKind.True;
            string name = el.TryGetProperty("Name", out var nEl) ? nEl.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(name)) continue;

            string id = el.TryGetProperty("ID", out var idEl) ? idEl.GetString() ?? "" : "";
            long size = !isDir && el.TryGetProperty("Size", out var sEl) && sEl.TryGetInt64(out var sv) ? sv : 0;
            string mime = el.TryGetProperty("MimeType", out var mEl) ? mEl.GetString() ?? "" : "";
            string md5 = isDir ? string.Empty : ExtractMd5FromElement(el);
            DateTime modLocal = el.TryGetProperty("ModTime", out var mtEl) && DateTimeOffset.TryParse(mtEl.GetString(), out var dto)
                ? dto.LocalDateTime
                : DateTime.MinValue;

            string itemRelPath = string.IsNullOrEmpty(cleanFolder) ? name : $"{cleanFolder}/{name}";
            string? webLink = !string.IsNullOrWhiteSpace(id)
                ? (isDir ? $"https://drive.google.com/drive/folders/{id}" : $"https://drive.google.com/file/d/{id}/view")
                : null;

            items.Add(new DriveExplorerItem
            {
                Id = id,
                Name = name,
                RelativePath = itemRelPath,
                IsDirectory = isDir,
                SizeBytes = size,
                MimeType = mime,
                ModifiedLocal = modLocal,
                Md5Checksum = md5,
                WebViewLink = webLink
            });
        }

        return items
            .OrderByDescending(i => i.IsDirectory)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task CreateFolderAsync(
        GoogleAccountProfile account,
        string parentRelativePath,
        string newFolderName,
        CancellationToken cancellationToken = default)
    {
        string rcloneExe = await EnsureRcloneExecutableAsync(cancellationToken).ConfigureAwait(false);
        string cleanParent = NormalizeDriveRelativePath(parentRelativePath);
        string target = string.IsNullOrEmpty(cleanParent)
            ? $"{account.AccountId}:{newFolderName.Trim()}"
            : $"{account.AccountId}:{cleanParent}/{newFolderName.Trim()}";

        var (exit, _, err) = await WithEphemeralConfigAsync(
            account.AccountId,
            syncBackUpdatedTokens: true,
            cfgPath => RunProcessCaptureAsync(
                rcloneExe,
                ["mkdir", target, "--config", cfgPath],
                cancellationToken)).ConfigureAwait(false);

        if (exit != 0)
        {
            throw new IOException(
                LocalizationService.Instance.IsIndonesian
                    ? $"Gagal membuat folder: {err}"
                    : $"Failed to create folder: {err}");
        }
    }

    public async Task RenameEntryAsync(
        GoogleAccountProfile account,
        DriveExplorerItem item,
        string newName,
        CancellationToken cancellationToken = default)
    {
        string rcloneExe = await EnsureRcloneExecutableAsync(cancellationToken).ConfigureAwait(false);
        string oldRel = NormalizeDriveRelativePath(item.RelativePath);
        string? parentDir = Path.GetDirectoryName(oldRel)?.Replace('\\', '/');
        string newRel = string.IsNullOrWhiteSpace(parentDir) ? newName.Trim() : $"{parentDir}/{newName.Trim()}";

        var (exit, _, err) = await WithEphemeralConfigAsync(
            account.AccountId,
            syncBackUpdatedTokens: true,
            cfgPath => RunProcessCaptureAsync(
                rcloneExe,
                ["moveto", $"{account.AccountId}:{oldRel}", $"{account.AccountId}:{newRel}", "--config", cfgPath],
                cancellationToken)).ConfigureAwait(false);

        if (exit != 0)
        {
            throw new IOException(
                LocalizationService.Instance.IsIndonesian
                    ? $"Gagal mengganti nama: {err}"
                    : $"Failed to rename item: {err}");
        }
    }

    public async Task DeleteEntryAsync(
        GoogleAccountProfile account,
        DriveExplorerItem item,
        CancellationToken cancellationToken = default)
    {
        string rcloneExe = await EnsureRcloneExecutableAsync(cancellationToken).ConfigureAwait(false);
        string rel = NormalizeDriveRelativePath(item.RelativePath);
        string cmd = item.IsDirectory ? "purge" : "deletefile";

        var (exit, _, err) = await WithEphemeralConfigAsync(
            account.AccountId,
            syncBackUpdatedTokens: true,
            cfgPath => RunProcessCaptureAsync(
                rcloneExe,
                [cmd, $"{account.AccountId}:{rel}", "--config", cfgPath],
                cancellationToken)).ConfigureAwait(false);

        if (exit != 0)
        {
            throw new IOException(
                LocalizationService.Instance.IsIndonesian
                    ? $"Gagal menghapus item di Google Drive: {err}"
                    : $"Failed to delete item on Google Drive: {err}");
        }
    }

    public async Task DownloadEntryToLocalFolderAsync(
        GoogleAccountProfile account,
        DriveExplorerItem item,
        string destinationFolder,
        IProgress<(long Bytes, double Speed)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string rcloneExe = await EnsureRcloneExecutableAsync(cancellationToken).ConfigureAwait(false);
        string rel = NormalizeDriveRelativePath(item.RelativePath);
        string localTarget = Path.Combine(destinationFolder, item.Name);

        await WithEphemeralConfigAsync(
            account.AccountId,
            syncBackUpdatedTokens: true,
            async cfgPath =>
            {
                var args = new List<string>
                {
                    item.IsDirectory ? "copy" : "copyto",
                    $"{account.AccountId}:{rel}",
                    localTarget,
                    "--stats", "150ms",
                    "--use-json-log",
                    "-v",
                    "--config", cfgPath
                };

                await RunUploadWithJsonStatsAsync(
                    rcloneExe,
                    args,
                    Math.Max(1, item.SizeBytes),
                    p => progress?.Report((p.Bytes, p.Speed)),
                    cancellationToken).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
    }

    public async Task UploadLocalFileToDriveFolderAsync(
        GoogleAccountProfile account,
        string localFilePath,
        string targetRelativeFolder,
        IProgress<(long Bytes, double Speed)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string rcloneExe = await EnsureRcloneExecutableAsync(cancellationToken).ConfigureAwait(false);
        string cleanFolder = NormalizeDriveRelativePath(targetRelativeFolder);
        string fileName = Path.GetFileName(localFilePath);
        string remoteDest = string.IsNullOrEmpty(cleanFolder)
            ? $"{account.AccountId}:{fileName}"
            : $"{account.AccountId}:{cleanFolder}/{fileName}";

        await WithEphemeralConfigAsync(
            account.AccountId,
            syncBackUpdatedTokens: true,
            async cfgPath =>
            {
                var args = new List<string>
                {
                    "copyto",
                    localFilePath,
                    remoteDest,
                    "--drive-chunk-size", "2M",
                    "--stats", "150ms",
                    "--use-json-log",
                    "-v",
                    "--config", cfgPath
                };

                await RunUploadWithJsonStatsAsync(
                    rcloneExe,
                    args,
                    new FileInfo(localFilePath).Length,
                    p => progress?.Report((p.Bytes, p.Speed)),
                    cancellationToken).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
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

    public static bool TryParseRcloneStatsJsonLine(string jsonLine, out long bytesSent, out double speedBytesPerSec)
        => TryParseRcloneStatsJsonLine(jsonLine, out bytesSent, out speedBytesPerSec, out _);

    public static bool TryParseRcloneStatsJsonLine(
        string jsonLine,
        out long bytesSent,
        out double speedBytesPerSec,
        out double? etaSeconds)
    {
        bytesSent = 0;
        speedBytesPerSec = 0;
        etaSeconds = null;
        if (string.IsNullOrWhiteSpace(jsonLine) || !jsonLine.TrimStart().StartsWith('{')) return false;

        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            if (!doc.RootElement.TryGetProperty("stats", out var stats) || stats.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (stats.TryGetProperty("bytes", out var bEl) && bEl.TryGetInt64(out var b))
            {
                bytesSent = b;
            }

            if (stats.TryGetProperty("speed", out var sEl) && sEl.TryGetDouble(out var topSpd) && topSpd > 0.1)
            {
                speedBytesPerSec = topSpd;
            }

            if (stats.TryGetProperty("eta", out var etaEl) && etaEl.ValueKind == JsonValueKind.Number && etaEl.TryGetDouble(out var topEta) && topEta >= 0)
            {
                etaSeconds = topEta;
            }

            if (stats.TryGetProperty("transferring", out var trArr) &&
                trArr.ValueKind == JsonValueKind.Array &&
                trArr.GetArrayLength() > 0)
            {
                var first = trArr[0];
                if (first.TryGetProperty("bytes", out var tbEl) && tbEl.TryGetInt64(out var tb) && tb >= 0)
                {
                    bytesSent = tb;
                }

                if (first.TryGetProperty("speed", out var tsEl) && tsEl.TryGetDouble(out var trSpd) && trSpd > 0.1)
                {
                    speedBytesPerSec = trSpd;
                }
                else if (speedBytesPerSec <= 0.1 &&
                         first.TryGetProperty("speedAvg", out var saEl) &&
                         saEl.TryGetDouble(out var avgSpd) && avgSpd > 0.1)
                {
                    speedBytesPerSec = avgSpd;
                }

                if (first.TryGetProperty("eta", out var tEtaEl) && tEtaEl.ValueKind == JsonValueKind.Number && tEtaEl.TryGetDouble(out var trEta) && trEta >= 0)
                {
                    etaSeconds = trEta;
                }
            }

            if (speedBytesPerSec <= 0.1 &&
                bytesSent > 0 &&
                stats.TryGetProperty("elapsedTime", out var elTime) &&
                elTime.TryGetDouble(out var sec) &&
                sec > 0.05)
            {
                speedBytesPerSec = bytesSent / sec;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task RunUploadWithJsonStatsAsync(
        string rcloneExe,
        List<string> args,
        long totalBytes,
        Action<(long Bytes, double Speed)>? onProgress,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = rcloneExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        var errorTail = new StringBuilder();

        try
        {
            proc.Start();
            using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            Task<string> drainStdOut = proc.StandardOutput.ReadToEndAsync(ct);

            while (await proc.StandardError.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (TryParseRcloneStatsJsonLine(line, out long sent, out double spd))
                {
                    long clamped = totalBytes > 0 ? Math.Min(totalBytes, sent) : sent;
                    onProgress?.Invoke((clamped, spd));
                }
                else if (line.Contains("\"level\":\"error\"", StringComparison.OrdinalIgnoreCase))
                {
                    errorTail.AppendLine(line);
                }
            }

            await Task.WhenAll(drainStdOut, proc.WaitForExitAsync(ct)).ConfigureAwait(false);
            if (proc.ExitCode != 0)
            {
                ct.ThrowIfCancellationRequested();
                throw new IOException(
                    LocalizationService.Instance.IsIndonesian
                        ? $"Rclone transfer gagal (kode {proc.ExitCode}): {errorTail}"
                        : $"Rclone transfer failed (code {proc.ExitCode}): {errorTail}");
            }
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    private static string ExtractMd5FromElement(JsonElement el)
    {
        if (el.TryGetProperty("Hashes", out var hashesEl) && hashesEl.ValueKind == JsonValueKind.Object)
        {
            if (hashesEl.TryGetProperty("md5", out var md5El))
                return (md5El.GetString() ?? string.Empty).ToLowerInvariant();
            if (hashesEl.TryGetProperty("MD5", out var md5UpperEl))
                return (md5UpperEl.GetString() ?? string.Empty).ToLowerInvariant();
        }
        return string.Empty;
    }

    private static string NormalizeDriveRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        return path.Replace('\\', '/').Trim('/');
    }

    internal void WriteOrUpdateDriveRemoteInConfig(string remoteName, string tokenJson)
    {
        lock (_configIoLock)
        {
            string existing = ReadDecryptedVaultConfigTextUnsafe();
            var sectionRegex = new Regex($@"\[{Regex.Escape(remoteName)}\][^\[]*", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            existing = sectionRegex.Replace(existing, string.Empty).Trim();

            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(existing))
            {
                sb.AppendLine(existing);
                sb.AppendLine();
            }

            sb.AppendLine($"[{remoteName}]");
            sb.AppendLine("type = drive");
            sb.AppendLine("scope = drive");
            sb.AppendLine($"token = {tokenJson.Replace("\r", "").Replace("\n", "")}");

            WriteEncryptedVaultConfigTextUnsafe(sb.ToString());
        }
    }

    public void RemoveRemoteFromConfig(string remoteName)
    {
        lock (_configIoLock)
        {
            string existing = ReadDecryptedVaultConfigTextUnsafe();
            if (string.IsNullOrWhiteSpace(existing)) return;
            var sectionRegex = new Regex($@"\[{Regex.Escape(remoteName)}\][^\[]*", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            string updated = sectionRegex.Replace(existing, string.Empty).Trim();
            WriteEncryptedVaultConfigTextUnsafe(updated);
        }
    }

    private void MigrateLegacyPlaintextConfigIfPresent()
    {
        lock (_configIoLock)
        {
            if (!File.Exists(_legacyPlaintextConfigPath)) return;

            try
            {
                string legacyText = File.ReadAllText(_legacyPlaintextConfigPath, Encoding.UTF8).Trim();
                if (!string.IsNullOrWhiteSpace(legacyText))
                {
                    string existingEncrypted = ReadDecryptedVaultConfigTextUnsafe().Trim();
                    string merged = string.IsNullOrWhiteSpace(existingEncrypted)
                        ? legacyText
                        : $"{existingEncrypted}\n\n{legacyText}";
                    WriteEncryptedVaultConfigTextUnsafe(merged);
                    AppDiagnosticsLogger.LogInfo("Auth", "Konfigurasi token Rclone plaintext lama berhasil dimigrasikan ke rclone_vault.dpapi terenkripsi DPAPI.");
                }
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.LogWarning("Auth", $"Gagal memigrasikan rclone_vault.conf lama: {ex.Message}");
                return;
            }

            DpapiTokenProtector.SecureDeleteFile(_legacyPlaintextConfigPath);
        }
    }

    private void CleanupOrphanedEphemeralConfigs()
    {
        try
        {
            foreach (string file in Directory.GetFiles(_appDataRoot, ".rclone_ephemeral_*.conf"))
            {
                DpapiTokenProtector.SecureDeleteFile(file);
            }
        }
        catch
        {
        }
    }

    private string ReadDecryptedVaultConfigText()
    {
        lock (_configIoLock)
        {
            return ReadDecryptedVaultConfigTextUnsafe();
        }
    }

    private string ReadDecryptedVaultConfigTextUnsafe()
    {
        if (!File.Exists(_encryptedConfigPath)) return string.Empty;

        try
        {
            byte[] encrypted = File.ReadAllBytes(_encryptedConfigPath);
            if (encrypted.Length == 0) return string.Empty;
            return DpapiTokenProtector.UnprotectToString(encrypted);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.LogError("Auth", $"Gagal mendekripsi rclone_vault.dpapi: {ex.Message}");
            return string.Empty;
        }
    }

    private void WriteEncryptedVaultConfigTextUnsafe(string content)
    {
        DpapiTokenProtector.WriteProtectedStringAtomic(_encryptedConfigPath, content ?? string.Empty);
    }

    private static string ExtractRemoteSection(string fullIni, string remoteName)
    {
        if (string.IsNullOrWhiteSpace(fullIni) || string.IsNullOrWhiteSpace(remoteName)) return string.Empty;
        var match = Regex.Match(
            fullIni,
            $@"\[{Regex.Escape(remoteName)}\][^\[]*",
            RegexOptions.Multiline | RegexOptions.IgnoreCase);
        return match.Success ? match.Value.Trim() + Environment.NewLine : string.Empty;
    }

    private void MergeUpdatedRemoteSectionIntoVault(string remoteName, string ephemeralIniContent)
    {
        string updatedSection = ExtractRemoteSection(ephemeralIniContent, remoteName).Trim();
        if (string.IsNullOrWhiteSpace(updatedSection)) return;

        lock (_configIoLock)
        {
            string currentFull = ReadDecryptedVaultConfigTextUnsafe();
            string currentSection = ExtractRemoteSection(currentFull, remoteName).Trim();
            if (string.Equals(currentSection, updatedSection, StringComparison.Ordinal))
            {
                return;
            }

            var sectionRegex = new Regex($@"\[{Regex.Escape(remoteName)}\][^\[]*", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            string withoutRemote = sectionRegex.Replace(currentFull, string.Empty).Trim();

            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(withoutRemote))
            {
                sb.AppendLine(withoutRemote);
                sb.AppendLine();
            }
            sb.AppendLine(updatedSection);
            WriteEncryptedVaultConfigTextUnsafe(sb.ToString());
        }
    }

    private async Task<T> WithEphemeralConfigAsync<T>(
        string? scopeRemoteName,
        bool syncBackUpdatedTokens,
        Func<string, Task<T>> operation)
    {
        string ephemeralPath = Path.Combine(_appDataRoot, $".rclone_ephemeral_{Guid.NewGuid():N}.conf");
        try
        {
            string scopedContent = string.Empty;
            if (!string.IsNullOrWhiteSpace(scopeRemoteName))
            {
                string fullContent = ReadDecryptedVaultConfigText();
                scopedContent = ExtractRemoteSection(fullContent, scopeRemoteName);
            }

            await File.WriteAllTextAsync(ephemeralPath, scopedContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)).ConfigureAwait(false);
            try
            {
                File.SetAttributes(ephemeralPath, FileAttributes.Hidden | FileAttributes.Temporary);
            }
            catch
            {
            }

            return await operation(ephemeralPath).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (syncBackUpdatedTokens &&
                    !string.IsNullOrWhiteSpace(scopeRemoteName) &&
                    File.Exists(ephemeralPath))
                {
                    string updatedScoped = File.ReadAllText(ephemeralPath, Encoding.UTF8);
                    MergeUpdatedRemoteSectionIntoVault(scopeRemoteName, updatedScoped);
                }
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.LogWarning("Auth", $"Gagal menyinkronkan ulang token Rclone terenkripsi: {ex.Message}");
            }
            finally
            {
                DpapiTokenProtector.SecureDeleteFile(ephemeralPath);
            }
        }
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessCaptureAsync(
        string fileName,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();

            using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            Task<string> outTask = proc.StandardOutput.ReadToEndAsync(ct);
            Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);
            await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(ct)).ConfigureAwait(false);

            return (proc.ExitCode, await outTask, await errTask);
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    private static string BuildRemoteName(string permissionId)
    {
        var sb = new StringBuilder("sv_");
        foreach (char c in permissionId)
        {
            if (char.IsLetterOrDigit(c)) sb.Append(c);
        }
        return sb.ToString();
    }
}
