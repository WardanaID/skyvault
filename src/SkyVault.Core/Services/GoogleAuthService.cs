using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using SkyVault.Core.Data;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public static class GoogleOAuthGuideUrls
{
    public const string CreateProjectUrl = "https://console.cloud.google.com/projectcreate";
    public const string EnableDriveApiUrl = "https://console.cloud.google.com/apis/library/drive.googleapis.com";
    public const string AuthOverviewUrl = "https://console.cloud.google.com/auth/overview";
    public const string AuthAudienceUrl = "https://console.cloud.google.com/auth/audience";
    public const string AuthClientsUrl = "https://console.cloud.google.com/auth/clients";
}

public sealed record OAuthErrorDiagnosis(
    string FriendlyMessage,
    string? RecoveryUrl,
    string? RecoveryActionLabel);

public sealed partial class GoogleAuthService
{
    [GeneratedRegex(@"https://console\.(?:developers|cloud)\.google\.com/[^\s\]\""\'\)]+", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex GoogleConsoleUrlRegex();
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
        MigrateAllLegacyPlaintextTokens();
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
        ValidateCredentialsJson(rawJson);
        DpapiTokenProtector.WriteProtectedStringAtomic(_encryptedCredentialsPath, rawJson);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Validates a Google Cloud OAuth Desktop credentials JSON string and returns beginner-friendly
    /// localized errors when a user accidentally uploads a Service Account key, Web client JSON, or malformed file.
    /// </summary>
    public static ClientSecrets ValidateCredentialsJson(string rawJson, LocalizationService? locOverride = null)
    {
        var loc = locOverride ?? LocalizationService.Instance;
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            throw new InvalidOperationException(loc["OAuthDlgInvalidJsonFormat"]);
        }

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException(loc["OAuthDlgInvalidJsonFormat"]);
            }

            if (doc.RootElement.TryGetProperty("type", out var typeProp) &&
                string.Equals(typeProp.GetString(), "service_account", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(loc["OAuthDlgServiceAccountNotSupported"]);
            }

            bool hasInstalled = doc.RootElement.TryGetProperty("installed", out _);
            bool hasWeb = doc.RootElement.TryGetProperty("web", out _);
            if (hasWeb && !hasInstalled)
            {
                throw new InvalidOperationException(loc["OAuthDlgWebClientNotSupported"]);
            }
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(loc["OAuthDlgInvalidJsonFormat"]);
        }

        ClientSecrets? secrets;
        try
        {
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes(rawJson));
            secrets = GoogleClientSecrets.FromStream(ms).Secrets;
        }
        catch (Exception)
        {
            throw new InvalidOperationException(loc["OAuthDlgInvalidJsonFormat"]);
        }

        if (string.IsNullOrWhiteSpace(secrets?.ClientId) || string.IsNullOrWhiteSpace(secrets.ClientSecret))
        {
            throw new InvalidOperationException(
                loc.IsIndonesian
                    ? "Format credentials.json tidak valid: ClientId atau ClientSecret kosong."
                    : "Invalid credentials.json format: ClientId or ClientSecret is empty.");
        }

        return secrets;
    }

    /// <summary>
    /// Translates common Google OAuth / Drive API failure messages into plain-language guidance
    /// paired with a direct Google Cloud Console link so beginners can fix the exact missing step.
    /// </summary>
    public static OAuthErrorDiagnosis DiagnoseAuthError(string? rawErrorMessage, LocalizationService? locOverride = null)
    {
        var loc = locOverride ?? LocalizationService.Instance;
        string msg = rawErrorMessage ?? string.Empty;

        var urlMatch = GoogleConsoleUrlRegex().Match(msg);
        string? extractedUrl = urlMatch.Success && Uri.TryCreate(urlMatch.Value, UriKind.Absolute, out _)
            ? urlMatch.Value
            : null;

        if (msg.Contains("SERVICE_DISABLED", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("accessNotConfigured", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("Drive API has not been used", StringComparison.OrdinalIgnoreCase) ||
            (extractedUrl is not null && extractedUrl.Contains("api", StringComparison.OrdinalIgnoreCase)))
        {
            return new OAuthErrorDiagnosis(
                loc["OAuthDlgErrApiDisabledHint"],
                extractedUrl ?? GoogleOAuthGuideUrls.EnableDriveApiUrl,
                loc["OAuthDlgEnableApiLink"]);
        }

        if (msg.Contains("redirect_uri_mismatch", StringComparison.OrdinalIgnoreCase))
        {
            return new OAuthErrorDiagnosis(
                loc["OAuthDlgErrRedirectHint"],
                GoogleOAuthGuideUrls.AuthClientsUrl,
                loc["OAuthDlgFixClientTypeLink"]);
        }

        if (msg.Contains("access_denied", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("test user", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("verification process", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("org_internal", StringComparison.OrdinalIgnoreCase))
        {
            return new OAuthErrorDiagnosis(
                loc["OAuthDlgErrTestUserHint"],
                GoogleOAuthGuideUrls.AuthAudienceUrl,
                loc["OAuthDlgFixTestUserLink"]);
        }

        return new OAuthErrorDiagnosis(
            loc.Format("OAuthDlgLoginFailedFormat", msg),
            extractedUrl,
            extractedUrl is not null ? loc["OAuthDlgEnableApiLink"] : null);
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
        byte[] plain;
        bool migratedLegacy = false;

        if (DpapiTokenProtector.IsProtectedBlob(encrypted))
        {
            plain = DpapiTokenProtector.UnprotectBytes(encrypted);
        }
        else
        {
            // Backward compatibility: unprotect legacy raw DPAPI blob and upgrade to versioned envelope
            plain = UnprotectLegacyBytes(encrypted);
            migratedLegacy = true;
        }

        try
        {
            if (migratedLegacy)
            {
                try
                {
                    DpapiTokenProtector.WriteProtectedBytesAtomic(_encryptedCredentialsPath, plain);
                }
                catch
                {
                }
            }

            using var ms = new MemoryStream(plain);
            return GoogleClientSecrets.FromStream(ms).Secrets;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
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
            new DpapiEncryptedDataStore(slotTokenDir));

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
            new DpapiEncryptedDataStore(tokenDir));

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

    public void RemoveAccountTokens(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return;
        string tokenDir = Path.Combine(_tokensBaseFolder, SanitizeFileName(accountId));
        if (!Directory.Exists(tokenDir)) return;

        try
        {
            foreach (string file in Directory.GetFiles(tokenDir))
            {
                DpapiTokenProtector.SecureDeleteFile(file);
            }
            Directory.Delete(tokenDir, recursive: true);
        }
        catch
        {
        }
    }

    public int MigrateAllLegacyPlaintextTokens()
    {
        if (!Directory.Exists(_tokensBaseFolder)) return 0;

        int migrated = 0;
        try
        {
            foreach (string subDir in Directory.GetDirectories(_tokensBaseFolder))
            {
                migrated += new DpapiEncryptedDataStore(subDir).MigratePlaintextFilesInDirectory();
            }
        }
        catch
        {
        }
        return migrated;
    }

    private static byte[] UnprotectLegacyBytes(byte[] encrypted)
    {
        if (OperatingSystem.IsWindows())
        {
            return ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        }
        throw new PlatformNotSupportedException("Windows DPAPI credential decryption requires Windows.");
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
