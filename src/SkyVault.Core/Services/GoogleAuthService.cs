using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Util.Store;
using SkyVault.Core.Data;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed class GoogleAuthService
{
    private static readonly string[] Scopes = [DriveService.Scope.Drive];
    private readonly SkyVaultDatabase _database;
    private readonly string _appDataRoot;
    private readonly string _encryptedCredentialsPath;
    private readonly string _tokensBaseFolder;

    public GoogleAuthService(SkyVaultDatabase database, string? customAppDataRoot = null)
    {
        _database = database;
        _appDataRoot = customAppDataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkyVault");
        Directory.CreateDirectory(_appDataRoot);

        _encryptedCredentialsPath = Path.Combine(_appDataRoot, "oauth_client.dpapi");
        _tokensBaseFolder = Path.Combine(_appDataRoot, "Tokens");
        Directory.CreateDirectory(_tokensBaseFolder);
    }

    public bool HasConfiguredCredentials() => File.Exists(_encryptedCredentialsPath);

    public async Task ImportCredentialsJsonAsync(string sourceJsonFilePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceJsonFilePath) || !File.Exists(sourceJsonFilePath))
        {
            throw new FileNotFoundException(
                LocalizationService.Instance.IsIndonesian
                    ? "File credentials.json tidak ditemukan."
                    : "credentials.json file was not found.",
                sourceJsonFilePath);
        }

        string rawJson = await File.ReadAllTextAsync(sourceJsonFilePath, cancellationToken);
        await SaveCredentialsJsonContentAsync(rawJson);
    }

    public Task SaveCredentialsJsonContentAsync(string rawJson)
    {
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(rawJson));
        var secrets = GoogleClientSecrets.FromStream(ms).Secrets;
        if (string.IsNullOrWhiteSpace(secrets?.ClientId) || string.IsNullOrWhiteSpace(secrets.ClientSecret))
        {
            throw new InvalidOperationException(
                LocalizationService.Instance.IsIndonesian
                    ? "Format credentials.json tidak valid: ClientId atau ClientSecret kosong."
                    : "Invalid credentials.json format: ClientId or ClientSecret is empty.");
        }

        byte[] plainBytes = Encoding.UTF8.GetBytes(rawJson);
        byte[] storedBytes = ProtectBytes(plainBytes);
        File.WriteAllBytes(_encryptedCredentialsPath, storedBytes);
        return Task.CompletedTask;
    }

    public ClientSecrets LoadClientSecrets()
    {
        if (!File.Exists(_encryptedCredentialsPath))
        {
            throw new InvalidOperationException(
                LocalizationService.Instance.IsIndonesian
                    ? "Kredensial OAuth belum dikonfigurasi. Jalankan Wizard Setup Kredensial terlebih dahulu."
                    : "OAuth credentials are not configured yet. Please run the OAuth Credentials Setup Wizard first.");
        }

        byte[] encrypted = File.ReadAllBytes(_encryptedCredentialsPath);
        byte[] plain = UnprotectBytes(encrypted);
        using var ms = new MemoryStream(plain);
        return GoogleClientSecrets.FromStream(ms).Secrets;
    }

    public async Task<GoogleAccountProfile> ConnectNewAccountAsync(
        string defaultRootFolderName = "SkyVault Drone Footage",
        CancellationToken cancellationToken = default)
    {
        var secrets = LoadClientSecrets();
        string tempSlotId = $"slot_{Guid.NewGuid():N}";
        string slotTokenDir = Path.Combine(_tokensBaseFolder, tempSlotId);

        var credential = await GoogleWebAuthorizationBroker.AuthorizeAsync(
            secrets,
            Scopes,
            "user",
            cancellationToken,
            new FileDataStore(slotTokenDir, true));

        using var driveService = new DriveService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "SkyVault"
        });

        var aboutReq = driveService.About.Get();
        aboutReq.Fields = "user(permissionId, emailAddress, displayName), storageQuota(limit, usage, usageInDrive, usageInDriveTrash)";
        var about = await aboutReq.ExecuteAsync(cancellationToken);

        string emailAddr = about.User?.EmailAddress ?? tempSlotId;
        string accountIdResolved = !string.IsNullOrWhiteSpace(about.User?.PermissionId)
            ? about.User.PermissionId
            : emailAddr;

        var (resolvedQuotaUsed, resolvedQuotaTotal) = GoogleAccountProfile.ResolveStorageQuota(
            emailAddr,
            about.StorageQuota?.Limit,
            about.StorageQuota?.Usage,
            about.StorageQuota?.UsageInDrive);

        string finalTokenDir = Path.Combine(_tokensBaseFolder, SanitizeFileName(accountIdResolved));
        if (!string.Equals(slotTokenDir, finalTokenDir, StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists(finalTokenDir))
            {
                Directory.Delete(finalTokenDir, true);
            }
            Directory.Move(slotTokenDir, finalTokenDir);
        }

        var existingAccounts = await _database.GetAccountsAsync().ConfigureAwait(false);
        var existing = existingAccounts.FirstOrDefault(a =>
            string.Equals(a.AccountId, accountIdResolved, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a.AccountId, $"sv_{accountIdResolved}", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(emailAddr) && string.Equals(a.Email, emailAddr, StringComparison.OrdinalIgnoreCase)));

        string rootFolderId = existing?.RootFolderId ?? string.Empty;
        if (rootFolderId.StartsWith("sv_", StringComparison.OrdinalIgnoreCase))
        {
            rootFolderId = string.Empty;
        }
        string rootFolderName = existing?.RootFolderName ?? defaultRootFolderName;

        if (string.IsNullOrWhiteSpace(rootFolderId))
        {
            rootFolderId = await EnsureRootFolderAsync(driveService, rootFolderName, cancellationToken).ConfigureAwait(false);
        }

        var profile = new GoogleAccountProfile
        {
            AccountId = accountIdResolved,
            Email = emailAddr,
            DisplayName = about.User?.DisplayName ?? emailAddr,
            AuthProvider = "CustomOAuth",
            QuotaUsedBytes = resolvedQuotaUsed,
            QuotaTotalBytes = resolvedQuotaTotal,
            RootFolderId = rootFolderId,
            RootFolderName = rootFolderName,
            IndexedClipCount = existing?.IndexedClipCount ?? 0,
            LastSyncedUtc = existing?.LastSyncedUtc,
            // Automatically activate the newly connected/upgraded CustomOAuth account so high-speed dedicated quota is used immediately!
            IsActiveUploadTarget = true
        };

        await _database.MergeAndUpsertAccountAsync(existing?.AccountId, profile).ConfigureAwait(false);
        AppDiagnosticsLogger.LogInfo(
            "Auth",
            $"Akun OAuth Kustom terhubung: {profile.Email} (MergedFrom={existing?.AccountId ?? "none"}, RootFolderId={rootFolderId})");
        return profile;
    }

    public async Task<(DriveService Service, UserCredential Credential)> CreateDriveClientAsync(
        string accountId,
        CancellationToken cancellationToken = default)
    {
        var secrets = LoadClientSecrets();
        string tokenDir = Path.Combine(_tokensBaseFolder, SanitizeFileName(accountId));

        var credential = await GoogleWebAuthorizationBroker.AuthorizeAsync(
            secrets,
            Scopes,
            "user",
            cancellationToken,
            new FileDataStore(tokenDir, true));

        var service = new DriveService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "SkyVault"
        });

        return (service, credential);
    }

    public async Task<bool> TryRefreshAccountProfileAsync(
        GoogleAccountProfile accountSnapshot,
        CancellationToken cancellationToken = default)
    {
        if (accountSnapshot.IsRcloneProvider || !HasConfiguredCredentials())
        {
            return false;
        }

        string tokenDir = Path.Combine(_tokensBaseFolder, SanitizeFileName(accountSnapshot.AccountId));
        if (!Directory.Exists(tokenDir) || Directory.GetFiles(tokenDir).Length == 0)
        {
            return false;
        }

        try
        {
            var (service, _) = await CreateDriveClientAsync(accountSnapshot.AccountId, cancellationToken).ConfigureAwait(false);
            using (service)
            {
                var aboutReq = service.About.Get();
                aboutReq.Fields = "user(emailAddress, displayName), storageQuota(limit, usage, usageInDrive, usageInDriveTrash)";
                var about = await aboutReq.ExecuteAsync(cancellationToken).ConfigureAwait(false);

                string resolvedEmail = !string.IsNullOrWhiteSpace(about.User?.EmailAddress)
                    ? about.User.EmailAddress
                    : accountSnapshot.Email;
                string resolvedName = !string.IsNullOrWhiteSpace(about.User?.DisplayName)
                    ? about.User.DisplayName
                    : accountSnapshot.DisplayName;

                var (resolvedUsed, resolvedTotal) = GoogleAccountProfile.ResolveStorageQuota(
                    resolvedEmail,
                    about.StorageQuota?.Limit,
                    about.StorageQuota?.Usage,
                    about.StorageQuota?.UsageInDrive);

                if (resolvedEmail != accountSnapshot.Email ||
                    resolvedName != accountSnapshot.DisplayName ||
                    resolvedUsed != accountSnapshot.QuotaUsedBytes ||
                    resolvedTotal != accountSnapshot.QuotaTotalBytes)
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
                    return true;
                }
            }
        }
        catch
        {
            // Ignore offline startup or expired custom credentials
        }

        return false;
    }

    public static async Task<string> EnsureRootFolderAsync(
        DriveService driveService,
        string folderName,
        CancellationToken cancellationToken = default)
    {
        string escaped = folderName.Replace("'", "\\'");
        var listReq = driveService.Files.List();
        listReq.Q = $"mimeType = 'application/vnd.google-apps.folder' and name = '{escaped}' and 'root' in parents and trashed = false";
        listReq.Fields = "files(id, name)";
        listReq.PageSize = 5;
        var found = await listReq.ExecuteAsync(cancellationToken);

        if (found.Files is { Count: > 0 })
        {
            return found.Files[0].Id;
        }

        var folderMeta = new Google.Apis.Drive.v3.Data.File
        {
            Name = folderName,
            MimeType = "application/vnd.google-apps.folder",
            Parents = ["root"]
        };

        var createReq = driveService.Files.Create(folderMeta);
        createReq.Fields = "id, name";
        var created = await createReq.ExecuteAsync(cancellationToken);
        return created.Id;
    }

    private static byte[] ProtectBytes(byte[] plain)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
        }
        return plain;
    }

    private static byte[] UnprotectBytes(byte[] encrypted)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        }
        return encrypted;
    }

    private static string SanitizeFileName(string raw)
    {
        foreach (var ch in Path.GetInvalidFileNameChars())
        {
            raw = raw.Replace(ch, '_');
        }
        return raw;
    }
}
