using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace SkyVault.Core.Services;

/// <summary>
/// Resolves portable, collision-free thumbnail cache paths with primary storage directly inside
/// a hidden <c>.skyvault-cache\thumbs</c> folder on local watched source drives and automatic
/// fallback to the app-local cache directory for read-only media, removable SD cards, or cloud-only clips.
/// </summary>
public sealed class ThumbnailCachePathResolver
{
    public const string SourceCacheFolderName = ".skyvault-cache";
    public const string SourceThumbsSubfolderName = "thumbs";
    public const int MinimumValidImageBytes = 256;

    private readonly string _appLocalThumbDir;
    private readonly ConcurrentDictionary<string, bool> _writableSourceRoots = new(StringComparer.OrdinalIgnoreCase);

    public ThumbnailCachePathResolver(string? appLocalThumbDir = null)
    {
        _appLocalThumbDir = !string.IsNullOrWhiteSpace(appLocalThumbDir)
            ? appLocalThumbDir
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SkyVault",
                "LocalThumbs");
        Directory.CreateDirectory(_appLocalThumbDir);
    }

    public string AppLocalThumbDirectory => _appLocalThumbDir;

    /// <summary>
    /// Computes a deterministic, filesystem-safe, collision-resistant cache key (no extension).
    /// </summary>
    public static string BuildCacheKey(
        string? md5Checksum,
        string? driveFileId,
        string? relativePath,
        string fileName,
        long sizeBytes,
        long lastWriteUtcTicks)
    {
        if (!string.IsNullOrWhiteSpace(md5Checksum))
        {
            return SanitizeKey(md5Checksum.Trim().ToLowerInvariant());
        }

        if (!string.IsNullOrWhiteSpace(relativePath) && sizeBytes > 0 && lastWriteUtcTicks > 0)
        {
            string normRel = relativePath.Replace('\\', '/').Trim().ToLowerInvariant();
            string signature = $"{normRel}|{sizeBytes}|{lastWriteUtcTicks}";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(signature));
            return $"loc_{Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant()}";
        }

        if (CloudStreamService.IsRealGoogleDriveFileId(driveFileId))
        {
            return SanitizeKey(driveFileId!.Trim());
        }

        string safeBase = SanitizeKey(Path.GetFileNameWithoutExtension(fileName ?? string.Empty));
        return lastWriteUtcTicks > 0
            ? $"{safeBase}_{sizeBytes}_{lastWriteUtcTicks}"
            : $"{safeBase}_{sizeBytes}";
    }

    /// <summary>
    /// Returns the legacy fallback filename key (<c>{baseName}_{sizeBytes}</c>) used by earlier versions
    /// so existing cached thumbnails continue to hit seamlessly without re-extraction.
    /// </summary>
    public static string BuildLegacyFallbackKey(string fileName, long sizeBytes)
    {
        string safeBase = SanitizeKey(Path.GetFileNameWithoutExtension(fileName ?? string.Empty));
        return $"{safeBase}_{sizeBytes}";
    }

    /// <summary>
    /// Returns the hidden <c>&lt;sourceRoot&gt;\.skyvault-cache\thumbs</c> path for a local source root.
    /// </summary>
    public static string GetSourceCacheThumbDir(string sourceRoot)
    {
        return Path.Combine(sourceRoot, SourceCacheFolderName, SourceThumbsSubfolderName);
    }

    /// <summary>
    /// Resolves the canonical destination path where a newly extracted thumbnail should be saved.
    /// Prefers the source drive's hidden <c>.skyvault-cache\thumbs</c> for writable non-removable local sources
    /// so large footage drives remain self-contained without filling the OS drive.
    /// </summary>
    public string GetPreferredWritePath(
        string? sourceRoot,
        bool isRemovableSource,
        string? md5Checksum,
        string? driveFileId,
        string? relativePath,
        string fileName,
        long sizeBytes,
        long lastWriteUtcTicks)
    {
        string key = BuildCacheKey(md5Checksum, driveFileId, relativePath, fileName, sizeBytes, lastWriteUtcTicks);

        if (!isRemovableSource &&
            !string.IsNullOrWhiteSpace(sourceRoot) &&
            EnsureWritableSourceThumbDir(sourceRoot, out string sourceThumbDir))
        {
            return Path.Combine(sourceThumbDir, $"{key}.jpg");
        }

        return Path.Combine(_appLocalThumbDir, $"{key}.jpg");
    }

    /// <summary>
    /// Resolves the canonical app-local cache path (primarily used for cloud-only clips).
    /// </summary>
    public string GetAppLocalCanonicalPath(string? md5Checksum, string? driveFileId, string fileName, long sizeBytes)
    {
        string key = BuildCacheKey(md5Checksum, driveFileId, relativePath: null, fileName, sizeBytes, lastWriteUtcTicks: 0);
        return Path.Combine(_appLocalThumbDir, $"{key}.jpg");
    }

    /// <summary>
    /// Searches source-drive cache first, then app-local cache (current + legacy keys), returning the
    /// first non-empty, structurally valid JPEG/PNG thumbnail path. Automatically removes 0-byte corrupt remnants.
    /// </summary>
    public string? TryResolveExistingThumbnail(
        string? sourceRoot,
        string? md5Checksum,
        string? driveFileId,
        string? relativePath,
        string fileName,
        long sizeBytes,
        long lastWriteUtcTicks)
    {
        var candidateKeys = new List<string>(4);
        string primaryKey = BuildCacheKey(md5Checksum, driveFileId, relativePath, fileName, sizeBytes, lastWriteUtcTicks);
        candidateKeys.Add(primaryKey);

        if (!string.IsNullOrWhiteSpace(relativePath) && sizeBytes > 0 && lastWriteUtcTicks > 0 && !string.IsNullOrWhiteSpace(md5Checksum))
        {
            string localSigKey = BuildCacheKey(null, null, relativePath, fileName, sizeBytes, lastWriteUtcTicks);
            if (!candidateKeys.Contains(localSigKey, StringComparer.OrdinalIgnoreCase))
            {
                candidateKeys.Add(localSigKey);
            }
        }

        if (!string.IsNullOrWhiteSpace(driveFileId))
        {
            string idKey = SanitizeKey(driveFileId.Trim());
            if (!candidateKeys.Contains(idKey, StringComparer.OrdinalIgnoreCase))
            {
                candidateKeys.Add(idKey);
            }
        }

        string legacyKey = BuildLegacyFallbackKey(fileName, sizeBytes);
        if (!candidateKeys.Contains(legacyKey, StringComparer.OrdinalIgnoreCase))
        {
            candidateKeys.Add(legacyKey);
        }

        // 1. Prefer portable source-drive cache when present
        if (!string.IsNullOrWhiteSpace(sourceRoot))
        {
            string sourceThumbDir = GetSourceCacheThumbDir(sourceRoot);
            if (Directory.Exists(sourceThumbDir))
            {
                foreach (string key in candidateKeys)
                {
                    string candidate = Path.Combine(sourceThumbDir, $"{key}.jpg");
                    if (IsValidCachedThumbnailFile(candidate, deleteIfCorrupt: true))
                    {
                        return candidate;
                    }
                }
            }
        }

        // 2. Fall back to app-local cache
        foreach (string key in candidateKeys)
        {
            string candidate = Path.Combine(_appLocalThumbDir, $"{key}.jpg");
            if (IsValidCachedThumbnailFile(candidate, deleteIfCorrupt: true))
            {
                return candidate;
            }
        }

        return null;
    }

    public bool EnsureWritableSourceThumbDir(string sourceRoot, out string sourceThumbDir)
    {
        sourceThumbDir = GetSourceCacheThumbDir(sourceRoot);
        if (string.IsNullOrWhiteSpace(sourceRoot))
        {
            return false;
        }

        string normalizedRoot;
        try
        {
            normalizedRoot = Path.GetFullPath(sourceRoot).TrimEnd('\\', '/');
        }
        catch
        {
            return false;
        }

        if (_writableSourceRoots.TryGetValue(normalizedRoot, out bool cachedWritable))
        {
            if (cachedWritable && Directory.Exists(sourceThumbDir))
            {
                return true;
            }

            if (!cachedWritable)
            {
                return false;
            }
        }

        try
        {
            if (!Directory.Exists(sourceRoot))
            {
                return false;
            }

            string cacheRoot = Path.Combine(sourceRoot, SourceCacheFolderName);
            Directory.CreateDirectory(cacheRoot);
            try
            {
                var attrs = File.GetAttributes(cacheRoot);
                if ((attrs & FileAttributes.Hidden) == 0)
                {
                    File.SetAttributes(cacheRoot, attrs | FileAttributes.Hidden);
                }
            }
            catch
            {
                // Setting Hidden attribute is best-effort on non-NTFS filesystems
            }

            Directory.CreateDirectory(sourceThumbDir);

            // Lightweight write probe once per source root
            string probe = Path.Combine(sourceThumbDir, $".probe_{Environment.ProcessId}_{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(probe, [0x01]);
            File.Delete(probe);

            _writableSourceRoots[normalizedRoot] = true;
            return true;
        }
        catch
        {
            _writableSourceRoots[normalizedRoot] = false;
            return false;
        }
    }

    public void MarkSourceRootReadOnly(string sourceRoot)
    {
        if (string.IsNullOrWhiteSpace(sourceRoot)) return;
        try
        {
            string normalizedRoot = Path.GetFullPath(sourceRoot).TrimEnd('\\', '/');
            _writableSourceRoots[normalizedRoot] = false;
        }
        catch
        {
        }
    }

    /// <summary>
    /// Validates that a file exists, meets minimum byte length, and starts with valid JPEG/PNG/BMP/WebP/GIF magic bytes.
    /// Optionally cleans up 0-byte or truncated garbage files left behind by interrupted writes.
    /// </summary>
    public static bool IsValidCachedThumbnailFile(string? path, bool deleteIfCorrupt = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return false;

            if (fi.Length < MinimumValidImageBytes)
            {
                if (deleteIfCorrupt)
                {
                    TryDeleteQuietly(path);
                }
                return false;
            }

            Span<byte> header = stackalloc byte[12];
            int read;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                read = fs.Read(header);
            }

            bool validMagic = HasValidImageHeader(header[..read]);
            if (!validMagic && deleteIfCorrupt)
            {
                TryDeleteQuietly(path);
            }
            return validMagic;
        }
        catch
        {
            return false;
        }
    }

    public static bool HasValidImageHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 4) return false;

        // JPEG: FF D8 FF
        if (header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
            return true;

        // PNG: 89 50 4E 47
        if (header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47)
            return true;

        // BMP: 42 4D
        if (header[0] == 0x42 && header[1] == 0x4D)
            return true;

        // GIF: 47 49 46 38
        if (header[0] == 0x47 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x38)
            return true;

        // WebP: RIFF....WEBP
        if (header.Length >= 12 &&
            header[0] == 0x52 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x46 &&
            header[8] == 0x57 && header[9] == 0x45 && header[10] == 0x42 && header[11] == 0x50)
            return true;

        return false;
    }

    /// <summary>
    /// Atomically writes validated image bytes to <paramref name="destinationPath"/> via a sibling temp file.
    /// </summary>
    public static async Task<bool> WriteImageBytesAtomicallyAsync(
        string destinationPath,
        byte[] imageBytes,
        CancellationToken ct = default)
    {
        if (imageBytes is null || imageBytes.Length < MinimumValidImageBytes || !HasValidImageHeader(imageBytes))
        {
            return false;
        }

        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(tempPath, imageBytes, ct).ConfigureAwait(false);
            File.Move(tempPath, destinationPath, overwrite: true);
            return true;
        }
        catch
        {
            TryDeleteQuietly(tempPath);
            throw;
        }
    }

    private static string SanitizeKey(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "thumb";

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 || c == ' ' ? '_' : c);
        }
        string cleaned = sb.ToString().Trim('_', '.');
        return string.IsNullOrWhiteSpace(cleaned) ? "thumb" : cleaned;
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
