using System.IO.Compression;
using System.Text;
using SkyVault.Core.Data;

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
