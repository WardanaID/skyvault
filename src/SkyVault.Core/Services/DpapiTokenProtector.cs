using System.Security.Cryptography;
using System.Text;
using Google.Apis.Json;
using Google.Apis.Util.Store;

namespace SkyVault.Core.Services;

/// <summary>
/// Encrypts and decrypts sensitive OAuth/Rclone token blobs at rest using Windows DPAPI
/// (<see cref="DataProtectionScope.CurrentUser"/>) with application-specific entropy and an explicit envelope header.
/// </summary>
public static class DpapiTokenProtector
{
    private static readonly byte[] MagicHeader = "SVDPAPI1"u8.ToArray();
    private static readonly byte[] VaultEntropy = "SkyVault.GoogleDrive.TokenVault.v1"u8.ToArray();

    public static bool IsProtectedBlob(ReadOnlySpan<byte> data)
    {
        return data.Length > MagicHeader.Length && data[..MagicHeader.Length].SequenceEqual(MagicHeader);
    }

    public static byte[] ProtectBytes(byte[] plainBytes)
    {
        ArgumentNullException.ThrowIfNull(plainBytes);

        byte[] payload;
        if (OperatingSystem.IsWindows())
        {
            payload = ProtectedData.Protect(plainBytes, VaultEntropy, DataProtectionScope.CurrentUser);
        }
        else
        {
            throw new PlatformNotSupportedException("Windows DPAPI token encryption requires Windows.");
        }

        byte[] envelope = new byte[MagicHeader.Length + payload.Length];
        Buffer.BlockCopy(MagicHeader, 0, envelope, 0, MagicHeader.Length);
        Buffer.BlockCopy(payload, 0, envelope, MagicHeader.Length, payload.Length);
        return envelope;
    }

    public static byte[] UnprotectBytes(byte[] protectedBlob)
    {
        ArgumentNullException.ThrowIfNull(protectedBlob);

        if (!IsProtectedBlob(protectedBlob))
        {
            throw new CryptographicException("Encrypted token envelope header is missing or corrupted.");
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows DPAPI token decryption requires Windows.");
        }

        byte[] cipher = new byte[protectedBlob.Length - MagicHeader.Length];
        Buffer.BlockCopy(protectedBlob, MagicHeader.Length, cipher, 0, cipher.Length);
        return ProtectedData.Unprotect(cipher, VaultEntropy, DataProtectionScope.CurrentUser);
    }

    public static byte[] ProtectString(string plainText)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(plainText);
        try
        {
            return ProtectBytes(utf8);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(utf8);
        }
    }

    public static string UnprotectToString(byte[] protectedBlob)
    {
        byte[] plain = UnprotectBytes(protectedBlob);
        try
        {
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static void WriteProtectedStringAtomic(string targetFilePath, string plainText)
    {
        string? dir = Path.GetDirectoryName(targetFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        byte[] protectedBytes = ProtectString(plainText);
        string tempPath = $"{targetFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(protectedBytes, 0, protectedBytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tempPath, targetFilePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    public static void WriteProtectedBytesAtomic(string targetFilePath, byte[] plainBytes)
    {
        string? dir = Path.GetDirectoryName(targetFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        byte[] protectedBytes = ProtectBytes(plainBytes);
        string tempPath = $"{targetFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(protectedBytes, 0, protectedBytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tempPath, targetFilePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    /// <summary>
    /// Overwrites file contents with zeros before deleting so transient or migrated plaintext token files
    /// do not linger unnecessarily on disk.
    /// </summary>
    public static void SecureDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        try
        {
            try
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }
            catch
            {
            }

            long length = new FileInfo(path).Length;
            if (length > 0 && length <= 16 * 1024 * 1024)
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
                byte[] zeros = new byte[(int)Math.Min(length, 8192)];
                long remaining = length;
                while (remaining > 0)
                {
                    int toWrite = (int)Math.Min(zeros.Length, remaining);
                    fs.Write(zeros, 0, toWrite);
                    remaining -= toWrite;
                }
                fs.Flush(flushToDisk: true);
            }
        }
        catch
        {
            // Fall through to best-effort delete
        }

        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }
}

/// <summary>
/// Drop-in encrypted replacement for Google's plaintext <see cref="FileDataStore"/>.
/// Encrypts every OAuth token payload using <see cref="DpapiTokenProtector"/> and transparently migrates
/// any legacy plaintext token files left by earlier SkyVault versions.
/// </summary>
public sealed class DpapiEncryptedDataStore : IDataStore
{
    public const string EncryptedExtension = ".dpapi";
    private readonly string _folderPath;

    public DpapiEncryptedDataStore(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            throw new ArgumentException("Token store folder path cannot be empty.", nameof(folderPath));
        }

        _folderPath = folderPath;
        Directory.CreateDirectory(_folderPath);
    }

    public string FolderPath => _folderPath;

    public Task StoreAsync<T>(string key, T value)
    {
        if (string.IsNullOrEmpty(key))
        {
            throw new ArgumentException("Key MUST have a value.", nameof(key));
        }

        Directory.CreateDirectory(_folderPath);
        string storedKey = GenerateStoredKey(key, typeof(T));
        string encPath = Path.Combine(_folderPath, storedKey + EncryptedExtension);
        string legacyPath = Path.Combine(_folderPath, storedKey);

        string json = NewtonsoftJsonSerializer.Instance.Serialize(value);
        DpapiTokenProtector.WriteProtectedStringAtomic(encPath, json);

        if (File.Exists(legacyPath))
        {
            DpapiTokenProtector.SecureDeleteFile(legacyPath);
        }

        return Task.CompletedTask;
    }

    public Task DeleteAsync<T>(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            throw new ArgumentException("Key MUST have a value.", nameof(key));
        }

        string storedKey = GenerateStoredKey(key, typeof(T));
        DpapiTokenProtector.SecureDeleteFile(Path.Combine(_folderPath, storedKey + EncryptedExtension));
        DpapiTokenProtector.SecureDeleteFile(Path.Combine(_folderPath, storedKey));
        return Task.CompletedTask;
    }

    public Task<T> GetAsync<T>(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            throw new ArgumentException("Key MUST have a value.", nameof(key));
        }

        string storedKey = GenerateStoredKey(key, typeof(T));
        string encPath = Path.Combine(_folderPath, storedKey + EncryptedExtension);
        string legacyPath = Path.Combine(_folderPath, storedKey);

        if (File.Exists(encPath))
        {
            try
            {
                byte[] encrypted = File.ReadAllBytes(encPath);
                string json = DpapiTokenProtector.UnprotectToString(encrypted);
                T value = NewtonsoftJsonSerializer.Instance.Deserialize<T>(json);

                if (File.Exists(legacyPath))
                {
                    DpapiTokenProtector.SecureDeleteFile(legacyPath);
                }

                return Task.FromResult(value);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.LogError(
                    "Auth",
                    $"Gagal mendekripsi token OAuth terenkripsi ({Path.GetFileName(encPath)}): {ex.Message}");
                return Task.FromResult(default(T)!);
            }
        }

        // Transparent backward-compatible migration from legacy plaintext Google FileDataStore
        if (File.Exists(legacyPath))
        {
            try
            {
                string legacyJson = File.ReadAllText(legacyPath, Encoding.UTF8);
                T parsed = NewtonsoftJsonSerializer.Instance.Deserialize<T>(legacyJson);

                DpapiTokenProtector.WriteProtectedStringAtomic(encPath, legacyJson);
                DpapiTokenProtector.SecureDeleteFile(legacyPath);

                AppDiagnosticsLogger.LogInfo(
                    "Auth",
                    $"Token OAuth plaintext lama berhasil dimigrasikan ke penyimpanan terenkripsi DPAPI ({Path.GetFileName(encPath)}).");

                return Task.FromResult(parsed);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.LogWarning(
                    "Auth",
                    $"Gagal memigrasikan token OAuth lama ({Path.GetFileName(legacyPath)}): {ex.Message}");
                return Task.FromResult(default(T)!);
            }
        }

        return Task.FromResult(default(T)!);
    }

    public Task ClearAsync()
    {
        if (Directory.Exists(_folderPath))
        {
            foreach (string file in Directory.GetFiles(_folderPath))
            {
                DpapiTokenProtector.SecureDeleteFile(file);
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Eagerly encrypts any legacy plaintext Google FileDataStore files in this directory to .dpapi
    /// and securely deletes the plaintext originals.
    /// </summary>
    public int MigratePlaintextFilesInDirectory()
    {
        if (!Directory.Exists(_folderPath)) return 0;

        int migrated = 0;
        foreach (string filePath in Directory.GetFiles(_folderPath))
        {
            string fileName = Path.GetFileName(filePath);
            if (fileName.EndsWith(EncryptedExtension, StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                byte[] raw = File.ReadAllBytes(filePath);
                if (raw.Length == 0 || DpapiTokenProtector.IsProtectedBlob(raw))
                {
                    continue;
                }

                string text = Encoding.UTF8.GetString(raw).Trim();
                if (!text.StartsWith('{') || !text.EndsWith('}'))
                {
                    continue;
                }

                string encPath = filePath + EncryptedExtension;
                if (!File.Exists(encPath))
                {
                    DpapiTokenProtector.WriteProtectedStringAtomic(encPath, text);
                }
                DpapiTokenProtector.SecureDeleteFile(filePath);
                migrated++;
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.LogWarning("Auth", $"Gagal mengenkripsi ulang berkas token lama '{fileName}': {ex.Message}");
            }
        }

        return migrated;
    }

    public static string GenerateStoredKey(string key, Type t)
    {
        string raw = $"{t.FullName}-{key}";
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            raw = raw.Replace(c, '_');
        }
        return raw;
    }
}
