using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed partial class RcloneDriveService
{
    [GeneratedRegex(@"--->\s*(?<json>\{[\s\S]*?\})\s*<---End paste", RegexOptions.Compiled)]
    private static partial Regex AuthorizeTokenBlockRegex();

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
}
