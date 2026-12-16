using System.Text;
using System.Text.RegularExpressions;

namespace SkyVault.Core.Services;

public sealed partial class RcloneDriveService
{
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
}
