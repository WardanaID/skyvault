using System.Text.Json;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed partial class RcloneDriveService
{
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

    private static string NormalizeDriveRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        return path.Replace('\\', '/').Trim('/');
    }
}
