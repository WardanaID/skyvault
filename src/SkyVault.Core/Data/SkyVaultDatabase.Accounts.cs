using Dapper;
using SkyVault.Core.Models;

namespace SkyVault.Core.Data;

public sealed partial class SkyVaultDatabase
{
    public async Task<List<GoogleAccountProfile>> GetAccountsAsync()
    {
        await using var conn = OpenConnection();
        var rows = await conn.QueryAsync<AccountRow>("SELECT * FROM google_accounts ORDER BY IsActiveUploadTarget DESC, Email ASC");
        return rows.Select(r => new GoogleAccountProfile
        {
            AccountId = r.AccountId,
            Email = r.Email,
            DisplayName = r.DisplayName,
            AuthProvider = string.IsNullOrWhiteSpace(r.AuthProvider) ? "CustomOAuth" : r.AuthProvider,
            QuotaUsedBytes = Math.Max(0L, r.QuotaUsedBytes),
            QuotaTotalBytes = GoogleAccountProfile.IsConsumerPersonalGoogleEmail(r.Email)
                ? Math.Max(0L, r.QuotaTotalBytes)
                : 0L,
            RootFolderId = r.RootFolderId,
            RootFolderName = r.RootFolderName,
            ChangePageToken = r.ChangePageToken,
            LastSyncedUtc = DateTime.TryParse(r.LastSyncedUtc, out var dt) ? dt.ToUniversalTime() : null,
            IndexedClipCount = r.IndexedClipCount,
            IsActiveUploadTarget = r.IsActiveUploadTarget != 0
        }).ToList();
    }

    public async Task UpsertAccountAsync(GoogleAccountProfile account)
    {
        await MergeAndUpsertAccountAsync(null, account);
    }

    public async Task MergeAndUpsertAccountAsync(string? oldAccountIdToMerge, GoogleAccountProfile account)
    {
        await using var conn = OpenConnection();
        await using var tx = await conn.BeginTransactionAsync();

        if (!string.IsNullOrWhiteSpace(oldAccountIdToMerge) &&
            !string.Equals(oldAccountIdToMerge, account.AccountId, StringComparison.Ordinal))
        {
            await conn.ExecuteAsync(
                "UPDATE cloud_files SET AccountId = @NewId, AccountEmail = @Email WHERE AccountId = @OldId",
                new { NewId = account.AccountId, account.Email, OldId = oldAccountIdToMerge },
                tx);

            await conn.ExecuteAsync(
                "UPDATE upload_jobs SET TargetAccountId = @NewId, TargetAccountEmail = @Email WHERE TargetAccountId = @OldId",
                new { NewId = account.AccountId, account.Email, OldId = oldAccountIdToMerge },
                tx);

            await conn.ExecuteAsync(
                "DELETE FROM google_accounts WHERE AccountId = @OldId",
                new { OldId = oldAccountIdToMerge },
                tx);
        }

        if (!string.IsNullOrWhiteSpace(account.Email))
        {
            await conn.ExecuteAsync(
                "UPDATE cloud_files SET AccountId = @NewId WHERE LOWER(AccountEmail) = LOWER(@Email) AND AccountId <> @NewId",
                new { NewId = account.AccountId, account.Email },
                tx);

            await conn.ExecuteAsync(
                "UPDATE upload_jobs SET TargetAccountId = @NewId WHERE LOWER(TargetAccountEmail) = LOWER(@Email) AND TargetAccountId <> @NewId",
                new { NewId = account.AccountId, account.Email },
                tx);
        }

        if (account.IsActiveUploadTarget)
        {
            await conn.ExecuteAsync("UPDATE google_accounts SET IsActiveUploadTarget = 0 WHERE AccountId <> @AccountId",
                new { account.AccountId },
                tx);
        }

        await conn.ExecuteAsync(
            """
            INSERT INTO google_accounts (
                AccountId, Email, DisplayName, AuthProvider, QuotaUsedBytes, QuotaTotalBytes,
                RootFolderId, RootFolderName, ChangePageToken, LastSyncedUtc,
                IndexedClipCount, IsActiveUploadTarget
            ) VALUES (
                @AccountId, @Email, @DisplayName, @AuthProvider, @QuotaUsedBytes, @QuotaTotalBytes,
                @RootFolderId, @RootFolderName, @ChangePageToken, @LastSyncedUtc,
                @IndexedClipCount, @IsActiveUploadTarget
            )
            ON CONFLICT(AccountId) DO UPDATE SET
                Email = excluded.Email,
                DisplayName = excluded.DisplayName,
                AuthProvider = excluded.AuthProvider,
                QuotaUsedBytes = excluded.QuotaUsedBytes,
                QuotaTotalBytes = excluded.QuotaTotalBytes,
                RootFolderId = excluded.RootFolderId,
                RootFolderName = excluded.RootFolderName,
                ChangePageToken = excluded.ChangePageToken,
                LastSyncedUtc = excluded.LastSyncedUtc,
                IndexedClipCount = excluded.IndexedClipCount,
                IsActiveUploadTarget = excluded.IsActiveUploadTarget
            """,
            new
            {
                account.AccountId,
                account.Email,
                account.DisplayName,
                account.AuthProvider,
                account.QuotaUsedBytes,
                account.QuotaTotalBytes,
                account.RootFolderId,
                account.RootFolderName,
                account.ChangePageToken,
                LastSyncedUtc = account.LastSyncedUtc?.ToString("O"),
                account.IndexedClipCount,
                IsActiveUploadTarget = account.IsActiveUploadTarget ? 1 : 0
            },
            tx);

        await tx.CommitAsync();
    }

    public async Task SetActiveAccountAsync(string accountId)
    {
        await using var conn = OpenConnection();
        await conn.ExecuteAsync("UPDATE google_accounts SET IsActiveUploadTarget = CASE WHEN AccountId = @AccountId THEN 1 ELSE 0 END",
            new { AccountId = accountId });
    }

    public async Task UpdateAccountRootFolderIdAsync(string accountId, string rootFolderId)
    {
        await using var conn = OpenConnection();
        await conn.ExecuteAsync(
            "UPDATE google_accounts SET RootFolderId = @RootFolderId WHERE AccountId = @AccountId",
            new { RootFolderId = rootFolderId, AccountId = accountId });
    }

    public async Task RemoveAccountAsync(string accountId)
    {
        await using var conn = OpenConnection();
        await conn.ExecuteAsync("DELETE FROM cloud_files WHERE AccountId = @AccountId", new { AccountId = accountId });
        await conn.ExecuteAsync("DELETE FROM google_accounts WHERE AccountId = @AccountId", new { AccountId = accountId });
    }

    private sealed class AccountRow
    {
        public string AccountId { get; set; } = "";
        public string Email { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string AuthProvider { get; set; } = "CustomOAuth";
        public long QuotaUsedBytes { get; set; }
        public long QuotaTotalBytes { get; set; }
        public string RootFolderId { get; set; } = "";
        public string RootFolderName { get; set; } = "";
        public string? ChangePageToken { get; set; }
        public string? LastSyncedUtc { get; set; }
        public int IndexedClipCount { get; set; }
        public long IsActiveUploadTarget { get; set; }
    }
}
