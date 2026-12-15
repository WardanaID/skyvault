using System.Globalization;
using Dapper;
using Microsoft.Data.Sqlite;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.Core.Data;

public sealed class SkyVaultDatabase
{
    private readonly string _connectionString;
    public string DatabasePath { get; }

    public SkyVaultDatabase(string? customDbPath = null)
    {
        DatabasePath = customDbPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkyVault",
            "skyvault.db");

        var dir = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    public async Task InitializeAsync()
    {
        await using var conn = OpenConnection();
        await conn.ExecuteAsync("""
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;

            CREATE TABLE IF NOT EXISTS google_accounts (
                AccountId TEXT PRIMARY KEY,
                Email TEXT NOT NULL,
                DisplayName TEXT NOT NULL,
                QuotaUsedBytes INTEGER NOT NULL DEFAULT 0,
                QuotaTotalBytes INTEGER NOT NULL DEFAULT 0,
                RootFolderId TEXT NOT NULL DEFAULT '',
                RootFolderName TEXT NOT NULL DEFAULT 'SkyVault Drone Footage',
                ChangePageToken TEXT,
                LastSyncedUtc TEXT,
                IndexedClipCount INTEGER NOT NULL DEFAULT 0,
                IsActiveUploadTarget INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS cloud_files (
                DriveFileId TEXT PRIMARY KEY,
                AccountId TEXT NOT NULL,
                AccountEmail TEXT NOT NULL,
                Name TEXT NOT NULL,
                RelativeFolderPath TEXT NOT NULL DEFAULT '',
                MimeType TEXT NOT NULL DEFAULT '',
                SizeBytes INTEGER NOT NULL,
                Md5Checksum TEXT NOT NULL,
                CaptureTimeUtc TEXT NOT NULL,
                Width INTEGER NOT NULL DEFAULT 0,
                Height INTEGER NOT NULL DEFAULT 0,
                DurationMs INTEGER NOT NULL DEFAULT 0,
                FrameRate REAL NOT NULL DEFAULT 0,
                ThumbnailCachePath TEXT,
                WebViewLink TEXT,
                HasCompanionSrt INTEGER NOT NULL DEFAULT 0,
                IsTrashed INTEGER NOT NULL DEFAULT 0
            );

            CREATE INDEX IF NOT EXISTS idx_cloud_files_size_md5
                ON cloud_files (SizeBytes, Md5Checksum, IsTrashed);

            CREATE INDEX IF NOT EXISTS idx_cloud_files_account
                ON cloud_files (AccountId);

            CREATE TABLE IF NOT EXISTS local_hash_cache (
                VolumeId TEXT NOT NULL,
                RelativePath TEXT NOT NULL,
                SizeBytes INTEGER NOT NULL,
                LastWriteUtcTicks INTEGER NOT NULL,
                Md5Checksum TEXT NOT NULL,
                UpdatedUtc TEXT NOT NULL,
                PRIMARY KEY (VolumeId, RelativePath)
            );

            CREATE TABLE IF NOT EXISTS upload_jobs (
                JobId TEXT PRIMARY KEY,
                FileName TEXT NOT NULL,
                SourcePath TEXT NOT NULL,
                CompanionSrtPath TEXT,
                StagingPath TEXT,
                UseStaging INTEGER NOT NULL DEFAULT 0,
                SizeBytes INTEGER NOT NULL,
                BytesSent INTEGER NOT NULL DEFAULT 0,
                Md5Checksum TEXT NOT NULL,
                TargetAccountId TEXT NOT NULL,
                TargetAccountEmail TEXT NOT NULL,
                SessionLabel TEXT NOT NULL DEFAULT '',
                CaptureTimeLocal TEXT NOT NULL,
                ResumableSessionUri TEXT,
                Status INTEGER NOT NULL,
                ErrorMessage TEXT
            );

            CREATE TABLE IF NOT EXISTS watched_folders (
                FolderPath TEXT PRIMARY KEY,
                DisplayName TEXT NOT NULL,
                AddedUtc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS app_settings (
                SettingKey TEXT PRIMARY KEY,
                SettingValue TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS geocode_cache (
                GridKey TEXT PRIMARY KEY,
                Latitude REAL NOT NULL,
                Longitude REAL NOT NULL,
                LocationName TEXT NOT NULL,
                UpdatedUtc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS footage_geo_cache (
                CacheKey TEXT PRIMARY KEY,
                Latitude REAL NOT NULL,
                Longitude REAL NOT NULL,
                LocationName TEXT NOT NULL DEFAULT '',
                UpdatedUtc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS footage_labels (
                ItemId TEXT PRIMARY KEY,
                IsFavorite INTEGER NOT NULL DEFAULT 0,
                FavoritedUtc TEXT,
                UpdatedUtc TEXT NOT NULL,
                PendingCloudSync INTEGER NOT NULL DEFAULT 0,
                CloudTagChunks INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS footage_label_keys (
                LookupKey TEXT PRIMARY KEY,
                ItemId TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_footage_label_keys_item
                ON footage_label_keys (ItemId);

            CREATE TABLE IF NOT EXISTS footage_tags (
                ItemId TEXT NOT NULL,
                TagName TEXT NOT NULL,
                NormalizedTag TEXT NOT NULL,
                CreatedUtc TEXT NOT NULL,
                PRIMARY KEY (ItemId, NormalizedTag)
            );

            CREATE INDEX IF NOT EXISTS idx_footage_tags_norm
                ON footage_tags (NormalizedTag);
            """);

        // Non-destructive schema migration for AuthProvider column on existing skyvault.db
        var cols = await conn.QueryAsync<string>("SELECT name FROM pragma_table_info('google_accounts')");
        if (!cols.Any(c => string.Equals(c, "AuthProvider", StringComparison.OrdinalIgnoreCase)))
        {
            await conn.ExecuteAsync("ALTER TABLE google_accounts ADD COLUMN AuthProvider TEXT NOT NULL DEFAULT 'CustomOAuth'");
        }

        // Non-destructive schema migration for cloud sync columns on existing footage_labels table
        var labelCols = (await conn.QueryAsync<string>("SELECT name FROM pragma_table_info('footage_labels')")).ToList();
        if (!labelCols.Any(c => string.Equals(c, "PendingCloudSync", StringComparison.OrdinalIgnoreCase)))
        {
            await conn.ExecuteAsync("ALTER TABLE footage_labels ADD COLUMN PendingCloudSync INTEGER NOT NULL DEFAULT 0");
        }
        if (!labelCols.Any(c => string.Equals(c, "CloudTagChunks", StringComparison.OrdinalIgnoreCase)))
        {
            await conn.ExecuteAsync("ALTER TABLE footage_labels ADD COLUMN CloudTagChunks INTEGER NOT NULL DEFAULT 0");
        }

        // Self-heal any cloud_files rows whose CaptureTimeUtc was previously overwritten with Google Drive sync date
        await HealCloudFileCaptureTimesInternalAsync(conn);
    }

    public async Task<Dictionary<(string VolumeId, string RelativePath), (long SizeBytes, long LastWriteUtcTicks, string Md5Checksum)>> LoadAllHashCacheAsync()
    {
        return await Task.Run(async () =>
        {
            await using var conn = OpenConnection();
            var rows = await conn.QueryAsync<HashCacheRow>(
                "SELECT VolumeId, RelativePath, SizeBytes, LastWriteUtcTicks, Md5Checksum FROM local_hash_cache");

            var dict = new Dictionary<(string, string), (long, long, string)>(
                EqualityComparer<(string, string)>.Create(
                    (a, b) => string.Equals(a.Item1, b.Item1, StringComparison.OrdinalIgnoreCase) &&
                              string.Equals(a.Item2, b.Item2, StringComparison.OrdinalIgnoreCase),
                    x => HashCode.Combine(
                        StringComparer.OrdinalIgnoreCase.GetHashCode(x.Item1),
                        StringComparer.OrdinalIgnoreCase.GetHashCode(x.Item2))));

            foreach (var r in rows)
            {
                dict[(r.VolumeId, r.RelativePath)] = (r.SizeBytes, r.LastWriteUtcTicks, r.Md5Checksum);
            }
            return dict;
        });
    }

    public async Task<string?> TryGetCachedMd5Async(string volumeId, string relativePath, long sizeBytes, long lastWriteUtcTicks)
    {
        await using var conn = OpenConnection();
        return await conn.QueryFirstOrDefaultAsync<string?>(
            """
            SELECT Md5Checksum
            FROM local_hash_cache
            WHERE VolumeId = @VolumeId
              AND RelativePath = @RelativePath
              AND SizeBytes = @SizeBytes
              AND LastWriteUtcTicks = @LastWriteUtcTicks
            """,
            new { VolumeId = volumeId, RelativePath = relativePath, SizeBytes = sizeBytes, LastWriteUtcTicks = lastWriteUtcTicks });
    }

    public async Task UpsertCachedMd5Async(string volumeId, string relativePath, long sizeBytes, long lastWriteUtcTicks, string md5Checksum)
    {
        await using var conn = OpenConnection();
        await conn.ExecuteAsync(
            """
            INSERT INTO local_hash_cache (VolumeId, RelativePath, SizeBytes, LastWriteUtcTicks, Md5Checksum, UpdatedUtc)
            VALUES (@VolumeId, @RelativePath, @SizeBytes, @LastWriteUtcTicks, @Md5Checksum, @UpdatedUtc)
            ON CONFLICT(VolumeId, RelativePath) DO UPDATE SET
                SizeBytes = excluded.SizeBytes,
                LastWriteUtcTicks = excluded.LastWriteUtcTicks,
                Md5Checksum = excluded.Md5Checksum,
                UpdatedUtc = excluded.UpdatedUtc
            """,
            new
            {
                VolumeId = volumeId,
                RelativePath = relativePath,
                SizeBytes = sizeBytes,
                LastWriteUtcTicks = lastWriteUtcTicks,
                Md5Checksum = md5Checksum.ToLowerInvariant(),
                UpdatedUtc = DateTime.UtcNow.ToString("O")
            });
    }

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

    public async Task ReplaceAccountCloudFilesAsync(string accountId, IEnumerable<CloudFileRecord> files)
    {
        await using var conn = OpenConnection();
        var existingRows = (await conn.QueryAsync<(string DriveFileId, string? ThumbnailCachePath, string CaptureTimeUtc, long SizeBytes, string Md5Checksum)>(
                "SELECT DriveFileId, ThumbnailCachePath, CaptureTimeUtc, SizeBytes, Md5Checksum FROM cloud_files WHERE AccountId = @AccountId",
                new { AccountId = accountId }))
            .ToList();

        var existingThumbs = new Dictionary<string, string?>(StringComparer.Ordinal);
        var existingCaptureById = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var existingCaptureBySizeMd5 = new Dictionary<(long Size, string Md5), DateTime>();

        foreach (var row in existingRows)
        {
            if (!string.IsNullOrWhiteSpace(row.ThumbnailCachePath))
            {
                existingThumbs[row.DriveFileId] = row.ThumbnailCachePath;
            }

            if (TryParseIsoUtc(row.CaptureTimeUtc, out var prevUtc) &&
                FootageTimestampResolver.IsPlausibleCaptureTime(prevUtc))
            {
                existingCaptureById[row.DriveFileId] = prevUtc;
                if (row.SizeBytes > 0 && !string.IsNullOrWhiteSpace(row.Md5Checksum))
                {
                    var smKey = (row.SizeBytes, row.Md5Checksum.ToLowerInvariant());
                    if (!existingCaptureBySizeMd5.TryGetValue(smKey, out var cur) || prevUtc < cur)
                    {
                        existingCaptureBySizeMd5[smKey] = prevUtc;
                    }
                }
            }
        }

        var (jobCaptureBySizeMd5, jobCaptureBySizeName) = await LoadKnownJobCaptureLookupsAsync(conn);

        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("DELETE FROM cloud_files WHERE AccountId = @AccountId", new { AccountId = accountId }, tx);

        var list = files.ToList();
        foreach (var f in list)
        {
            if (string.IsNullOrWhiteSpace(f.ThumbnailCachePath) &&
                existingThumbs.TryGetValue(f.DriveFileId, out var prevThumb) &&
                !string.IsNullOrWhiteSpace(prevThumb) &&
                File.Exists(prevThumb))
            {
                f.ThumbnailCachePath = prevThumb;
            }

            string normMd5 = (f.Md5Checksum ?? string.Empty).ToLowerInvariant();
            DateTime? prevCloudUtc = null;
            if (existingCaptureById.TryGetValue(f.DriveFileId, out var byIdUtc))
            {
                prevCloudUtc = byIdUtc;
            }
            else if (f.SizeBytes > 0 && !string.IsNullOrWhiteSpace(normMd5) &&
                     existingCaptureBySizeMd5.TryGetValue((f.SizeBytes, normMd5), out var byHashUtc))
            {
                prevCloudUtc = byHashUtc;
            }

            DateTime? knownJobLocal = null;
            if (f.SizeBytes > 0 && !string.IsNullOrWhiteSpace(normMd5) &&
                jobCaptureBySizeMd5.TryGetValue((f.SizeBytes, normMd5), out var jobByHash))
            {
                knownJobLocal = jobByHash;
            }
            else if (f.SizeBytes > 0 && !string.IsNullOrWhiteSpace(f.Name) &&
                     jobCaptureBySizeName.TryGetValue((f.SizeBytes, f.Name), out var jobByName))
            {
                knownJobLocal = jobByName;
            }

            f.CaptureTimeUtc = FootageTimestampResolver.HealCloudRecordCaptureTimeUtc(
                f,
                existingCloudCaptureUtc: prevCloudUtc,
                knownUploadJobCaptureLocal: knownJobLocal);

            await UpsertCloudFileInternalAsync(conn, f, tx);
        }

        await conn.ExecuteAsync(
            "UPDATE google_accounts SET IndexedClipCount = @Count, LastSyncedUtc = @Now WHERE AccountId = @AccountId",
            new { Count = list.Count(x => !x.IsTrashed), Now = DateTime.UtcNow.ToString("O"), AccountId = accountId },
            tx);

        await tx.CommitAsync();
    }

    public async Task UpdateCloudFileCaptureTimesBatchAsync(IEnumerable<(string DriveFileId, DateTime CaptureTimeUtc)> updates)
    {
        var list = updates
            .Where(u => !string.IsNullOrWhiteSpace(u.DriveFileId) && FootageTimestampResolver.IsPlausibleCaptureTime(u.CaptureTimeUtc))
            .ToList();
        if (list.Count == 0) return;

        await using var conn = OpenConnection();
        await using var tx = await conn.BeginTransactionAsync();
        foreach (var (driveFileId, captureTimeUtc) in list)
        {
            DateTime normalizedUtc = FootageTimestampResolver.NormalizeUtcCaptureTime(captureTimeUtc);
            await conn.ExecuteAsync(
                "UPDATE cloud_files SET CaptureTimeUtc = @CaptureTimeUtc WHERE DriveFileId = @DriveFileId",
                new { DriveFileId = driveFileId, CaptureTimeUtc = normalizedUtc.ToString("O") },
                tx);
        }
        await tx.CommitAsync();
    }

    private static async Task HealCloudFileCaptureTimesInternalAsync(SqliteConnection conn)
    {
        var cloudRows = (await conn.QueryAsync<CloudRow>("SELECT * FROM cloud_files WHERE IsTrashed = 0")).ToList();
        if (cloudRows.Count == 0) return;

        var (jobCaptureBySizeMd5, jobCaptureBySizeName) = await LoadKnownJobCaptureLookupsAsync(conn);
        var pendingUpdates = new List<(string DriveFileId, string CaptureTimeUtc)>();

        foreach (var r in cloudRows)
        {
            DateTime currentUtc = TryParseIsoUtc(r.CaptureTimeUtc, out var parsed) ? parsed : DateTime.UtcNow;
            string normMd5 = (r.Md5Checksum ?? string.Empty).ToLowerInvariant();

            DateTime? knownJobLocal = null;
            if (r.SizeBytes > 0 && !string.IsNullOrWhiteSpace(normMd5) &&
                jobCaptureBySizeMd5.TryGetValue((r.SizeBytes, normMd5), out var byHash))
            {
                knownJobLocal = byHash;
            }
            else if (r.SizeBytes > 0 && !string.IsNullOrWhiteSpace(r.Name) &&
                     jobCaptureBySizeName.TryGetValue((r.SizeBytes, r.Name), out var byName))
            {
                knownJobLocal = byName;
            }

            var probeRecord = new CloudFileRecord
            {
                DriveFileId = r.DriveFileId,
                Name = r.Name,
                RelativeFolderPath = r.RelativeFolderPath,
                SizeBytes = r.SizeBytes,
                Md5Checksum = normMd5,
                CaptureTimeUtc = currentUtc
            };

            DateTime healedUtc = FootageTimestampResolver.HealCloudRecordCaptureTimeUtc(
                probeRecord,
                existingCloudCaptureUtc: currentUtc,
                knownUploadJobCaptureLocal: knownJobLocal);

            if (Math.Abs((healedUtc - currentUtc).TotalSeconds) > 1.0)
            {
                pendingUpdates.Add((r.DriveFileId, healedUtc.ToString("O")));
            }
        }

        if (pendingUpdates.Count > 0)
        {
            await using var tx = await conn.BeginTransactionAsync();
            foreach (var u in pendingUpdates)
            {
                await conn.ExecuteAsync(
                    "UPDATE cloud_files SET CaptureTimeUtc = @CaptureTimeUtc WHERE DriveFileId = @DriveFileId",
                    new { u.CaptureTimeUtc, u.DriveFileId },
                    tx);
            }
            await tx.CommitAsync();
        }
    }

    private static async Task<(
        Dictionary<(long Size, string Md5), DateTime> BySizeMd5,
        Dictionary<(long Size, string Name), DateTime> BySizeName)> LoadKnownJobCaptureLookupsAsync(SqliteConnection conn)
    {
        var jobRows = await conn.QueryAsync<(string FileName, long SizeBytes, string Md5Checksum, string CaptureTimeLocal)>(
            "SELECT FileName, SizeBytes, Md5Checksum, CaptureTimeLocal FROM upload_jobs");

        var bySizeMd5 = new Dictionary<(long, string), DateTime>();
        var bySizeName = new Dictionary<(long, string), DateTime>(
            EqualityComparer<(long, string)>.Create(
                (a, b) => a.Item1 == b.Item1 && string.Equals(a.Item2, b.Item2, StringComparison.OrdinalIgnoreCase),
                x => HashCode.Combine(x.Item1, StringComparer.OrdinalIgnoreCase.GetHashCode(x.Item2))));

        foreach (var j in jobRows)
        {
            if (j.SizeBytes <= 0 || !TryParseIsoLocal(j.CaptureTimeLocal, out var localDt) ||
                !FootageTimestampResolver.IsPlausibleCaptureTime(localDt))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(j.Md5Checksum))
            {
                var key = (j.SizeBytes, j.Md5Checksum.ToLowerInvariant());
                if (!bySizeMd5.TryGetValue(key, out var existing) || localDt < existing)
                {
                    bySizeMd5[key] = localDt;
                }
            }

            if (!string.IsNullOrWhiteSpace(j.FileName))
            {
                var nKey = (j.SizeBytes, j.FileName);
                if (!bySizeName.TryGetValue(nKey, out var existing) || localDt < existing)
                {
                    bySizeName[nKey] = localDt;
                }
            }
        }

        return (bySizeMd5, bySizeName);
    }

    private static bool TryParseIsoUtc(string? raw, out DateTime utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            utc = dto.UtcDateTime;
            return true;
        }
        if (DateTime.TryParse(raw, out var dt))
        {
            utc = dt.ToUniversalTime();
            return true;
        }
        return false;
    }

    private static bool TryParseIsoLocal(string? raw, out DateTime local)
    {
        local = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            local = dto.LocalDateTime;
            return true;
        }
        if (DateTime.TryParse(raw, out var dt))
        {
            local = FootageTimestampResolver.NormalizeLocalCaptureTime(dt);
            return true;
        }
        return false;
    }

    public async Task UpdateCloudFileThumbnailPathAsync(string driveFileId, string thumbnailCachePath)
    {
        await using var conn = OpenConnection();
        await conn.ExecuteAsync(
            "UPDATE cloud_files SET ThumbnailCachePath = @Path WHERE DriveFileId = @Id",
            new { Path = thumbnailCachePath, Id = driveFileId });
    }

    public async Task RebindOrphanJobsToActiveAccountsAsync()
    {
        await using var conn = OpenConnection();
        await conn.ExecuteAsync(
            """
            UPDATE upload_jobs
            SET TargetAccountId = (
                SELECT a.AccountId FROM google_accounts a
                WHERE LOWER(a.Email) = LOWER(upload_jobs.TargetAccountEmail)
                LIMIT 1
            )
            WHERE TargetAccountId NOT IN (SELECT AccountId FROM google_accounts)
              AND EXISTS (
                SELECT 1 FROM google_accounts a
                WHERE LOWER(a.Email) = LOWER(upload_jobs.TargetAccountEmail)
              );
            """);
    }

    public async Task UpsertCloudFileAsync(CloudFileRecord file)
    {
        await using var conn = OpenConnection();
        await UpsertCloudFileInternalAsync(conn, file, null);
        await conn.ExecuteAsync(
            """
            UPDATE google_accounts
            SET IndexedClipCount = (SELECT COUNT(1) FROM cloud_files WHERE AccountId = @AccountId AND IsTrashed = 0),
                LastSyncedUtc = @Now
            WHERE AccountId = @AccountId
            """,
            new { file.AccountId, Now = DateTime.UtcNow.ToString("O") });
    }

    private static Task UpsertCloudFileInternalAsync(SqliteConnection conn, CloudFileRecord f, System.Data.Common.DbTransaction? tx)
    {
        return conn.ExecuteAsync(
            """
            INSERT INTO cloud_files (
                DriveFileId, AccountId, AccountEmail, Name, RelativeFolderPath,
                MimeType, SizeBytes, Md5Checksum, CaptureTimeUtc, Width, Height,
                DurationMs, FrameRate, ThumbnailCachePath, WebViewLink, HasCompanionSrt, IsTrashed
            ) VALUES (
                @DriveFileId, @AccountId, @AccountEmail, @Name, @RelativeFolderPath,
                @MimeType, @SizeBytes, @Md5Checksum, @CaptureTimeUtc, @Width, @Height,
                @DurationMs, @FrameRate, @ThumbnailCachePath, @WebViewLink, @HasCompanionSrt, @IsTrashed
            )
            ON CONFLICT(DriveFileId) DO UPDATE SET
                AccountId = excluded.AccountId,
                AccountEmail = excluded.AccountEmail,
                Name = excluded.Name,
                RelativeFolderPath = excluded.RelativeFolderPath,
                MimeType = excluded.MimeType,
                SizeBytes = excluded.SizeBytes,
                Md5Checksum = excluded.Md5Checksum,
                CaptureTimeUtc = excluded.CaptureTimeUtc,
                Width = excluded.Width,
                Height = excluded.Height,
                DurationMs = excluded.DurationMs,
                FrameRate = excluded.FrameRate,
                ThumbnailCachePath = COALESCE(excluded.ThumbnailCachePath, cloud_files.ThumbnailCachePath),
                WebViewLink = excluded.WebViewLink,
                HasCompanionSrt = excluded.HasCompanionSrt,
                IsTrashed = excluded.IsTrashed
            """,
            new
            {
                f.DriveFileId,
                f.AccountId,
                f.AccountEmail,
                f.Name,
                f.RelativeFolderPath,
                f.MimeType,
                f.SizeBytes,
                Md5Checksum = f.Md5Checksum.ToLowerInvariant(),
                CaptureTimeUtc = f.CaptureTimeUtc.ToString("O"),
                f.Width,
                f.Height,
                f.DurationMs,
                f.FrameRate,
                f.ThumbnailCachePath,
                f.WebViewLink,
                HasCompanionSrt = f.HasCompanionSrt ? 1 : 0,
                IsTrashed = f.IsTrashed ? 1 : 0
            },
            tx);
    }

    public async Task<List<CloudFileRecord>> GetActiveCloudFilesAsync()
    {
        await using var conn = OpenConnection();
        var rows = await conn.QueryAsync<CloudRow>("SELECT * FROM cloud_files WHERE IsTrashed = 0");
        return rows.Select(r => new CloudFileRecord
        {
            DriveFileId = r.DriveFileId,
            AccountId = r.AccountId,
            AccountEmail = r.AccountEmail,
            Name = r.Name,
            RelativeFolderPath = r.RelativeFolderPath,
            MimeType = r.MimeType,
            SizeBytes = r.SizeBytes,
            Md5Checksum = r.Md5Checksum,
            CaptureTimeUtc = TryParseIsoUtc(r.CaptureTimeUtc, out var dt) ? dt : DateTime.UtcNow,
            Width = r.Width,
            Height = r.Height,
            DurationMs = r.DurationMs,
            FrameRate = r.FrameRate,
            ThumbnailCachePath = r.ThumbnailCachePath,
            WebViewLink = r.WebViewLink,
            HasCompanionSrt = r.HasCompanionSrt != 0,
            IsTrashed = r.IsTrashed != 0
        }).ToList();
    }

    public async Task<List<WatchedFolderRecord>> GetWatchedFoldersAsync()
    {
        await using var conn = OpenConnection();
        var rows = await conn.QueryAsync<(string FolderPath, string DisplayName, string AddedUtc)>(
            "SELECT FolderPath, DisplayName, AddedUtc FROM watched_folders ORDER BY AddedUtc DESC");
        return rows.Select(r => new WatchedFolderRecord
        {
            FolderPath = r.FolderPath,
            DisplayName = r.DisplayName,
            AddedUtc = DateTime.TryParse(r.AddedUtc, out var dt) ? dt : DateTime.UtcNow
        }).ToList();
    }

    public async Task AddWatchedFolderAsync(string folderPath)
    {
        var full = Path.GetFullPath(folderPath);
        var name = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(name)) name = full;

        await using var conn = OpenConnection();
        await conn.ExecuteAsync(
            """
            INSERT INTO watched_folders (FolderPath, DisplayName, AddedUtc)
            VALUES (@FolderPath, @DisplayName, @AddedUtc)
            ON CONFLICT(FolderPath) DO NOTHING
            """,
            new { FolderPath = full, DisplayName = name, AddedUtc = DateTime.UtcNow.ToString("O") });
    }

    public async Task RemoveWatchedFolderAsync(string folderPath)
    {
        await using var conn = OpenConnection();
        await conn.ExecuteAsync("DELETE FROM watched_folders WHERE FolderPath = @FolderPath", new { FolderPath = folderPath });
    }

    public async Task UpsertUploadJobsBatchAsync(IEnumerable<UploadJobRecord> jobs)
    {
        await using var conn = OpenConnection();
        await using var tx = await conn.BeginTransactionAsync();
        foreach (var job in jobs)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO upload_jobs (
                    JobId, FileName, SourcePath, CompanionSrtPath, StagingPath, UseStaging,
                    SizeBytes, BytesSent, Md5Checksum, TargetAccountId, TargetAccountEmail,
                    SessionLabel, CaptureTimeLocal, ResumableSessionUri, Status, ErrorMessage
                ) VALUES (
                    @JobId, @FileName, @SourcePath, @CompanionSrtPath, @StagingPath, @UseStaging,
                    @SizeBytes, @BytesSent, @Md5Checksum, @TargetAccountId, @TargetAccountEmail,
                    @SessionLabel, @CaptureTimeLocal, @ResumableSessionUri, @Status, @ErrorMessage
                )
                ON CONFLICT(JobId) DO UPDATE SET
                    StagingPath = excluded.StagingPath,
                    UseStaging = excluded.UseStaging,
                    BytesSent = excluded.BytesSent,
                    Md5Checksum = excluded.Md5Checksum,
                    ResumableSessionUri = excluded.ResumableSessionUri,
                    Status = excluded.Status,
                    ErrorMessage = excluded.ErrorMessage
                """,
                new
                {
                    job.JobId,
                    job.FileName,
                    job.SourcePath,
                    job.CompanionSrtPath,
                    job.StagingPath,
                    UseStaging = job.UseStaging ? 1 : 0,
                    job.SizeBytes,
                    job.BytesSent,
                    Md5Checksum = (job.Md5Checksum ?? string.Empty).ToLowerInvariant(),
                    job.TargetAccountId,
                    job.TargetAccountEmail,
                    job.SessionLabel,
                    CaptureTimeLocal = job.CaptureTimeLocal.ToString("O"),
                    job.ResumableSessionUri,
                    Status = (int)job.Status,
                    job.ErrorMessage
                },
                tx);
        }
        await tx.CommitAsync();
    }

    public async Task UpsertUploadJobAsync(UploadJobRecord job)
    {
        await using var conn = OpenConnection();
        await conn.ExecuteAsync(
            """
            INSERT INTO upload_jobs (
                JobId, FileName, SourcePath, CompanionSrtPath, StagingPath, UseStaging,
                SizeBytes, BytesSent, Md5Checksum, TargetAccountId, TargetAccountEmail,
                SessionLabel, CaptureTimeLocal, ResumableSessionUri, Status, ErrorMessage
            ) VALUES (
                @JobId, @FileName, @SourcePath, @CompanionSrtPath, @StagingPath, @UseStaging,
                @SizeBytes, @BytesSent, @Md5Checksum, @TargetAccountId, @TargetAccountEmail,
                @SessionLabel, @CaptureTimeLocal, @ResumableSessionUri, @Status, @ErrorMessage
            )
            ON CONFLICT(JobId) DO UPDATE SET
                StagingPath = excluded.StagingPath,
                UseStaging = excluded.UseStaging,
                BytesSent = excluded.BytesSent,
                ResumableSessionUri = excluded.ResumableSessionUri,
                Status = excluded.Status,
                ErrorMessage = excluded.ErrorMessage
            """,
            new
            {
                job.JobId,
                job.FileName,
                job.SourcePath,
                job.CompanionSrtPath,
                job.StagingPath,
                UseStaging = job.UseStaging ? 1 : 0,
                job.SizeBytes,
                job.BytesSent,
                Md5Checksum = (job.Md5Checksum ?? string.Empty).ToLowerInvariant(),
                job.TargetAccountId,
                job.TargetAccountEmail,
                job.SessionLabel,
                CaptureTimeLocal = job.CaptureTimeLocal.ToString("O"),
                job.ResumableSessionUri,
                Status = (int)job.Status,
                job.ErrorMessage
            });
    }

    public async Task<List<UploadJobRecord>> GetUploadJobsAsync()
    {
        await using var conn = OpenConnection();
        var rows = await conn.QueryAsync<UploadJobRow>("SELECT * FROM upload_jobs");
        return rows.Select(r => new UploadJobRecord
        {
            JobId = r.JobId,
            FileName = r.FileName,
            SourcePath = r.SourcePath,
            CompanionSrtPath = r.CompanionSrtPath,
            StagingPath = r.StagingPath,
            UseStaging = r.UseStaging != 0,
            SizeBytes = r.SizeBytes,
            BytesSent = r.BytesSent,
            Md5Checksum = r.Md5Checksum,
            TargetAccountId = r.TargetAccountId,
            TargetAccountEmail = r.TargetAccountEmail,
            SessionLabel = r.SessionLabel,
            CaptureTimeLocal = TryParseIsoLocal(r.CaptureTimeLocal, out var dt) ? dt : DateTime.Now,
            ResumableSessionUri = r.ResumableSessionUri,
            Status = (FootageSyncStatus)r.Status,
            ErrorMessage = r.ErrorMessage
        }).ToList();
    }

    public async Task UpdateUploadJobStateByIdAsync(
        string jobId,
        long sizeBytes,
        long bytesSent,
        string md5Checksum,
        string? resumableSessionUri,
        FootageSyncStatus status,
        string? errorMessage)
    {
        await using var conn = OpenConnection();
        await conn.ExecuteAsync(
            "UPDATE upload_jobs SET SizeBytes = @SizeBytes, BytesSent = @BytesSent, Md5Checksum = CASE WHEN @Md5Checksum <> '' THEN @Md5Checksum ELSE Md5Checksum END, ResumableSessionUri = @ResumableSessionUri, Status = @Status, ErrorMessage = @ErrorMessage WHERE JobId = @JobId",
            new
            {
                JobId = jobId,
                SizeBytes = sizeBytes,
                BytesSent = bytesSent,
                Md5Checksum = (md5Checksum ?? string.Empty).ToLowerInvariant(),
                ResumableSessionUri = resumableSessionUri,
                Status = (int)status,
                ErrorMessage = errorMessage
            });
    }

    public async Task DeleteCompletedJobsAsync()
    {
        await using var conn = OpenConnection();
        await conn.ExecuteAsync(
            "DELETE FROM upload_jobs WHERE Status IN (@S1, @S2)",
            new { S1 = (int)FootageSyncStatus.SyncedBoth, S2 = (int)FootageSyncStatus.CloudOnly });
    }

    public async Task DeleteUploadJobAsync(string jobId)
    {
        await using var conn = OpenConnection();
        await conn.ExecuteAsync("DELETE FROM upload_jobs WHERE JobId = @JobId", new { JobId = jobId });
    }

    public async Task<AppSettingsModel> LoadSettingsAsync()
    {
        await using var conn = OpenConnection();
        var rows = await conn.QueryAsync<(string SettingKey, string SettingValue)>("SELECT SettingKey, SettingValue FROM app_settings");
        var map = rows.ToDictionary(x => x.SettingKey, x => x.SettingValue, StringComparer.OrdinalIgnoreCase);

        var model = new AppSettingsModel();
        if (map.TryGetValue(nameof(model.LanguageCode), out var lang)) model.LanguageCode = lang;
        if (map.TryGetValue(nameof(model.ThemeMode), out var theme)) model.ThemeMode = theme;
        if (map.TryGetValue(nameof(model.StagingFolderPath), out var stg) && !string.IsNullOrWhiteSpace(stg)) model.StagingFolderPath = stg;
        if (map.TryGetValue(nameof(model.AutoCleanStaging), out var ac) && bool.TryParse(ac, out var acb)) model.AutoCleanStaging = acb;
        if (map.TryGetValue(nameof(model.BandwidthLimitKbps), out var bw) && long.TryParse(bw, out var bwl)) model.BandwidthLimitKbps = bwl;
        if (map.TryGetValue(nameof(model.SyncProxyFiles), out var sp) && bool.TryParse(sp, out var spb)) model.SyncProxyFiles = spb;
        if (map.TryGetValue(nameof(model.MinimizeToTray), out var mt) && bool.TryParse(mt, out var mtb)) model.MinimizeToTray = mtb;
        // Live server verification before deletion is mandatory and cannot be disabled via persisted settings
        model.VerifyLiveBeforeDelete = true;
        if (map.TryGetValue(nameof(model.DefaultSessionLabel), out var sl)) model.DefaultSessionLabel = sl;
        if (map.TryGetValue(nameof(model.CloudStreamQuality), out var csq) && Enum.TryParse<CloudStreamQuality>(csq, ignoreCase: true, out var parsedQ))
        {
            model.CloudStreamQuality = parsedQ;
        }
        if (map.TryGetValue(nameof(model.AutoCheckUpdates), out var acu) && bool.TryParse(acu, out var acub))
        {
            model.AutoCheckUpdates = acub;
        }
        if (map.TryGetValue(nameof(model.LastSeenAppVersion), out var lastSeenVer))
        {
            model.LastSeenAppVersion = lastSeenVer;
        }
        if (map.TryGetValue(nameof(model.UiScalePercent), out var uiScaleRaw) && int.TryParse(uiScaleRaw, out var uiScaleParsed))
        {
            model.UiScalePercent = UiScalingPolicy.NormalizeUiScalePercent(uiScaleParsed);
        }
        if (map.TryGetValue(nameof(model.TextScalePercent), out var textScaleRaw) && int.TryParse(textScaleRaw, out var textScaleParsed))
        {
            model.TextScalePercent = UiScalingPolicy.NormalizeTextScalePercent(textScaleParsed);
        }
        return model;
    }

    public async Task SaveSettingsAsync(AppSettingsModel settings)
    {
        await using var conn = OpenConnection();
        await using var tx = await conn.BeginTransactionAsync();

        var pairs = new Dictionary<string, string>
        {
            [nameof(settings.LanguageCode)] = settings.LanguageCode,
            [nameof(settings.ThemeMode)] = settings.ThemeMode,
            [nameof(settings.StagingFolderPath)] = settings.StagingFolderPath,
            [nameof(settings.AutoCleanStaging)] = settings.AutoCleanStaging.ToString(),
            [nameof(settings.BandwidthLimitKbps)] = settings.BandwidthLimitKbps.ToString(),
            [nameof(settings.SyncProxyFiles)] = settings.SyncProxyFiles.ToString(),
            [nameof(settings.MinimizeToTray)] = settings.MinimizeToTray.ToString(),
            [nameof(settings.VerifyLiveBeforeDelete)] = bool.TrueString,
            [nameof(settings.DefaultSessionLabel)] = settings.DefaultSessionLabel ?? string.Empty,
            [nameof(settings.CloudStreamQuality)] = settings.CloudStreamQuality.ToString(),
            [nameof(settings.AutoCheckUpdates)] = settings.AutoCheckUpdates.ToString(),
            [nameof(settings.LastSeenAppVersion)] = settings.LastSeenAppVersion ?? string.Empty,
            [nameof(settings.UiScalePercent)] = UiScalingPolicy.NormalizeUiScalePercent(settings.UiScalePercent).ToString(CultureInfo.InvariantCulture),
            [nameof(settings.TextScalePercent)] = UiScalingPolicy.NormalizeTextScalePercent(settings.TextScalePercent).ToString(CultureInfo.InvariantCulture)
        };

        foreach (var kv in pairs)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO app_settings (SettingKey, SettingValue)
                VALUES (@Key, @Val)
                ON CONFLICT(SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue
                """,
                new { Key = kv.Key, Val = kv.Value },
                tx);
        }

        await tx.CommitAsync();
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

    private sealed class CloudRow
    {
        public string DriveFileId { get; set; } = "";
        public string AccountId { get; set; } = "";
        public string AccountEmail { get; set; } = "";
        public string Name { get; set; } = "";
        public string RelativeFolderPath { get; set; } = "";
        public string MimeType { get; set; } = "";
        public long SizeBytes { get; set; }
        public string Md5Checksum { get; set; } = "";
        public string CaptureTimeUtc { get; set; } = "";
        public int Width { get; set; }
        public int Height { get; set; }
        public long DurationMs { get; set; }
        public double FrameRate { get; set; }
        public string? ThumbnailCachePath { get; set; }
        public string? WebViewLink { get; set; }
        public long HasCompanionSrt { get; set; }
        public long IsTrashed { get; set; }
    }

    private sealed class UploadJobRow
    {
        public string JobId { get; set; } = "";
        public string FileName { get; set; } = "";
        public string SourcePath { get; set; } = "";
        public string? CompanionSrtPath { get; set; }
        public string? StagingPath { get; set; }
        public long UseStaging { get; set; }
        public long SizeBytes { get; set; }
        public long BytesSent { get; set; }
        public string Md5Checksum { get; set; } = "";
        public string TargetAccountId { get; set; } = "";
        public string TargetAccountEmail { get; set; } = "";
        public string SessionLabel { get; set; } = "";
        public string CaptureTimeLocal { get; set; } = "";
        public string? ResumableSessionUri { get; set; }
        public long Status { get; set; }
        public string? ErrorMessage { get; set; }
    }

    private sealed class HashCacheRow
    {
        public string VolumeId { get; set; } = "";
        public string RelativePath { get; set; } = "";
        public long SizeBytes { get; set; }
        public long LastWriteUtcTicks { get; set; }
        public string Md5Checksum { get; set; } = "";
    }

    public async Task<Dictionary<string, string>> LoadAllGeocodeCacheAsync()
    {
        await using var conn = OpenConnection();
        var rows = await conn.QueryAsync<(string GridKey, string LocationName)>(
            "SELECT GridKey, LocationName FROM geocode_cache WHERE LocationName <> ''");

        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (gridKey, locationName) in rows)
        {
            if (!string.IsNullOrWhiteSpace(gridKey) && !string.IsNullOrWhiteSpace(locationName))
            {
                dict[gridKey] = locationName;
            }
        }
        return dict;
    }

    public async Task UpsertGeocodeCacheAsync(string gridKey, double latitude, double longitude, string locationName)
    {
        if (string.IsNullOrWhiteSpace(gridKey) || string.IsNullOrWhiteSpace(locationName)) return;

        await using var conn = OpenConnection();
        await conn.ExecuteAsync(
            """
            INSERT INTO geocode_cache (GridKey, Latitude, Longitude, LocationName, UpdatedUtc)
            VALUES (@GridKey, @Latitude, @Longitude, @LocationName, @UpdatedUtc)
            ON CONFLICT(GridKey) DO UPDATE SET
                Latitude = excluded.Latitude,
                Longitude = excluded.Longitude,
                LocationName = excluded.LocationName,
                UpdatedUtc = excluded.UpdatedUtc
            """,
            new
            {
                GridKey = gridKey,
                Latitude = latitude,
                Longitude = longitude,
                LocationName = locationName.Trim(),
                UpdatedUtc = DateTime.UtcNow.ToString("O")
            });
    }

    public async Task<Dictionary<string, (double Latitude, double Longitude, string LocationName)>> LoadAllFootageGeoCacheAsync()
    {
        await using var conn = OpenConnection();
        var rows = await conn.QueryAsync<(string CacheKey, double Latitude, double Longitude, string LocationName)>(
            "SELECT CacheKey, Latitude, Longitude, LocationName FROM footage_geo_cache");

        var dict = new Dictionary<string, (double Latitude, double Longitude, string LocationName)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (!string.IsNullOrWhiteSpace(row.CacheKey))
            {
                dict[row.CacheKey] = (row.Latitude, row.Longitude, row.LocationName ?? string.Empty);
            }
        }
        return dict;
    }

    public async Task UpsertFootageGeoBatchAsync(
        IEnumerable<(string CacheKey, double Latitude, double Longitude, string LocationName)> entries)
    {
        var list = entries
            .Where(e => !string.IsNullOrWhiteSpace(e.CacheKey))
            .GroupBy(e => e.CacheKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .ToList();

        if (list.Count == 0) return;

        string nowUtc = DateTime.UtcNow.ToString("O");
        await using var conn = OpenConnection();
        await using var tx = await conn.BeginTransactionAsync();

        foreach (var entry in list)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO footage_geo_cache (CacheKey, Latitude, Longitude, LocationName, UpdatedUtc)
                VALUES (@CacheKey, @Latitude, @Longitude, @LocationName, @UpdatedUtc)
                ON CONFLICT(CacheKey) DO UPDATE SET
                    Latitude = excluded.Latitude,
                    Longitude = excluded.Longitude,
                    LocationName = CASE WHEN excluded.LocationName <> '' THEN excluded.LocationName ELSE footage_geo_cache.LocationName END,
                    UpdatedUtc = excluded.UpdatedUtc
                """,
                new
                {
                    CacheKey = entry.CacheKey,
                    entry.Latitude,
                    entry.Longitude,
                    LocationName = (entry.LocationName ?? string.Empty).Trim(),
                    UpdatedUtc = nowUtc
                },
                tx);
        }

        await tx.CommitAsync();
    }

    public async Task<List<FootageLabelSnapshot>> LoadAllFootageLabelsAsync(bool includeTombstones = false)
    {
        await using var conn = OpenConnection();

        var itemRows = (await conn.QueryAsync<(string ItemId, long IsFavorite, string UpdatedUtc, long PendingCloudSync, long CloudTagChunks)>(
                "SELECT ItemId, IsFavorite, UpdatedUtc, PendingCloudSync, CloudTagChunks FROM footage_labels"))
            .ToList();

        if (itemRows.Count == 0)
        {
            return [];
        }

        var map = new Dictionary<string, FootageLabelSnapshot>(StringComparer.Ordinal);
        foreach (var (itemId, isFav, updatedUtcStr, pendingSync, cloudChunks) in itemRows)
        {
            if (string.IsNullOrWhiteSpace(itemId)) continue;
            map[itemId] = new FootageLabelSnapshot
            {
                ItemId = itemId,
                IsFavorite = isFav != 0,
                UpdatedUtc = TryParseIsoUtc(updatedUtcStr, out var dt) ? dt : DateTime.UnixEpoch,
                PendingCloudSync = pendingSync != 0,
                CloudTagChunks = (int)Math.Max(0, cloudChunks)
            };
        }

        var keyRows = await conn.QueryAsync<(string LookupKey, string ItemId)>(
            "SELECT LookupKey, ItemId FROM footage_label_keys");
        foreach (var (lookupKey, itemId) in keyRows)
        {
            if (!string.IsNullOrWhiteSpace(lookupKey) && map.TryGetValue(itemId, out var snap))
            {
                snap.LookupKeys.Add(lookupKey);
            }
        }

        var tagRows = await conn.QueryAsync<(string ItemId, string TagName)>(
            "SELECT ItemId, TagName FROM footage_tags ORDER BY CreatedUtc ASC, TagName ASC");
        foreach (var (itemId, tagName) in tagRows)
        {
            if (!string.IsNullOrWhiteSpace(tagName) && map.TryGetValue(itemId, out var snap))
            {
                if (!snap.Tags.Any(t => string.Equals(t, tagName, StringComparison.OrdinalIgnoreCase)))
                {
                    snap.Tags.Add(tagName);
                }
            }
        }

        return includeTombstones
            ? map.Values.ToList()
            : map.Values.Where(s => s.HasActiveLabels).ToList();
    }

    public async Task<List<TagSummaryItem>> LoadAllPersistedTagSummariesAsync()
    {
        await using var conn = OpenConnection();
        var rows = await conn.QueryAsync<(string NormalizedTag, string TagName, int UsageCount)>(
            """
            SELECT NormalizedTag, MIN(TagName) AS TagName, COUNT(DISTINCT ItemId) AS UsageCount
            FROM footage_tags
            GROUP BY NormalizedTag
            ORDER BY UsageCount DESC, TagName ASC
            """);

        return rows
            .Where(r => !string.IsNullOrWhiteSpace(r.TagName))
            .Select(r => new TagSummaryItem
            {
                Name = r.TagName,
                NormalizedName = r.NormalizedTag,
                Count = r.UsageCount
            })
            .ToList();
    }

    public async Task<string?> SaveFootageLabelStateAsync(
        IReadOnlyList<string> lookupKeys,
        bool isFavorite,
        IReadOnlyList<string> tags,
        DateTime? updatedUtc = null,
        bool markPendingCloudSync = true,
        bool? keepTombstoneIfCleared = null)
    {
        var cleanKeys = lookupKeys
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (cleanKeys.Count == 0)
        {
            return null;
        }

        var normalizedTags = new List<(string Display, string Norm)>();
        var seenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawTag in tags)
        {
            string display = FootageLabelEngine.NormalizeTagDisplay(rawTag);
            if (string.IsNullOrEmpty(display)) continue;
            string norm = display.ToLowerInvariant();
            if (seenTags.Add(norm))
            {
                normalizedTags.Add((display, norm));
            }
        }

        await using var conn = OpenConnection();
        await using var tx = await conn.BeginTransactionAsync();

        // Resolve existing ItemId(s) matching strong keys first, then fallback keys
        var matchedIds = new List<string>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var key in cleanKeys.Where(k => !FootageLabelEngine.IsFallbackSignatureKey(k)))
        {
            var found = await conn.QueryFirstOrDefaultAsync<string?>(
                "SELECT ItemId FROM footage_label_keys WHERE LookupKey = @Key COLLATE NOCASE",
                new { Key = key },
                tx);
            if (!string.IsNullOrWhiteSpace(found) && seenIds.Add(found))
            {
                matchedIds.Add(found);
            }
        }

        if (matchedIds.Count == 0)
        {
            foreach (var key in cleanKeys.Where(FootageLabelEngine.IsFallbackSignatureKey))
            {
                var found = await conn.QueryFirstOrDefaultAsync<string?>(
                    "SELECT ItemId FROM footage_label_keys WHERE LookupKey = @Key COLLATE NOCASE",
                    new { Key = key },
                    tx);
                if (!string.IsNullOrWhiteSpace(found) && seenIds.Add(found))
                {
                    matchedIds.Add(found);
                }
            }
        }

        bool hasCloudIdentity = cleanKeys.Any(k => k.StartsWith("DRIVE::", StringComparison.OrdinalIgnoreCase));
        if (!hasCloudIdentity && matchedIds.Count > 0)
        {
            long driveKeyCount = await conn.QuerySingleAsync<long>(
                "SELECT COUNT(1) FROM footage_label_keys WHERE ItemId IN @Ids AND LookupKey LIKE 'DRIVE::%'",
                new { Ids = matchedIds },
                tx);
            hasCloudIdentity = driveKeyCount > 0;
        }

        bool shouldKeepTombstone = keepTombstoneIfCleared ?? hasCloudIdentity;

        if (!isFavorite && normalizedTags.Count == 0 && !shouldKeepTombstone)
        {
            foreach (var id in matchedIds)
            {
                await conn.ExecuteAsync("DELETE FROM footage_tags WHERE ItemId = @ItemId", new { ItemId = id }, tx);
                await conn.ExecuteAsync("DELETE FROM footage_label_keys WHERE ItemId = @ItemId", new { ItemId = id }, tx);
                await conn.ExecuteAsync("DELETE FROM footage_labels WHERE ItemId = @ItemId", new { ItemId = id }, tx);
            }
            await tx.CommitAsync();
            return null;
        }

        string primaryId = matchedIds.Count > 0 ? matchedIds[0] : Guid.NewGuid().ToString("N");
        DateTime effectiveUtc = updatedUtc.HasValue
            ? (updatedUtc.Value.Kind == DateTimeKind.Utc ? updatedUtc.Value : updatedUtc.Value.ToUniversalTime())
            : DateTime.UtcNow;
        string nowUtcStr = effectiveUtc.ToString("O");

        int existingCloudChunks = 0;
        if (matchedIds.Count > 0)
        {
            existingCloudChunks = (int)await conn.QuerySingleAsync<long>(
                "SELECT COALESCE(MAX(CloudTagChunks), 0) FROM footage_labels WHERE ItemId IN @Ids",
                new { Ids = matchedIds },
                tx);
        }

        // Merge away any duplicate ItemIds that previously split before hash/cloud reconciliation
        for (int i = 1; i < matchedIds.Count; i++)
        {
            string dupId = matchedIds[i];
            await conn.ExecuteAsync(
                "UPDATE OR IGNORE footage_label_keys SET ItemId = @PrimaryId WHERE ItemId = @DupId",
                new { PrimaryId = primaryId, DupId = dupId },
                tx);
            await conn.ExecuteAsync("DELETE FROM footage_label_keys WHERE ItemId = @DupId", new { DupId = dupId }, tx);
            await conn.ExecuteAsync("DELETE FROM footage_tags WHERE ItemId = @DupId", new { DupId = dupId }, tx);
            await conn.ExecuteAsync("DELETE FROM footage_labels WHERE ItemId = @DupId", new { DupId = dupId }, tx);
        }

        await conn.ExecuteAsync(
            """
            INSERT INTO footage_labels (ItemId, IsFavorite, FavoritedUtc, UpdatedUtc, PendingCloudSync, CloudTagChunks)
            VALUES (@ItemId, @IsFavorite, @FavoritedUtc, @UpdatedUtc, @PendingCloudSync, @CloudTagChunks)
            ON CONFLICT(ItemId) DO UPDATE SET
                IsFavorite = excluded.IsFavorite,
                FavoritedUtc = CASE
                    WHEN excluded.IsFavorite = 1 AND footage_labels.FavoritedUtc IS NULL THEN excluded.UpdatedUtc
                    WHEN excluded.IsFavorite = 0 THEN NULL
                    ELSE footage_labels.FavoritedUtc
                END,
                UpdatedUtc = excluded.UpdatedUtc,
                PendingCloudSync = excluded.PendingCloudSync,
                CloudTagChunks = MAX(footage_labels.CloudTagChunks, excluded.CloudTagChunks)
            """,
            new
            {
                ItemId = primaryId,
                IsFavorite = isFavorite ? 1 : 0,
                FavoritedUtc = isFavorite ? nowUtcStr : null,
                UpdatedUtc = nowUtcStr,
                PendingCloudSync = markPendingCloudSync ? 1 : 0,
                CloudTagChunks = existingCloudChunks
            },
            tx);

        foreach (var key in cleanKeys)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO footage_label_keys (LookupKey, ItemId)
                VALUES (@LookupKey, @ItemId)
                ON CONFLICT(LookupKey) DO UPDATE SET ItemId = excluded.ItemId
                """,
                new { LookupKey = key, ItemId = primaryId },
                tx);
        }

        await conn.ExecuteAsync("DELETE FROM footage_tags WHERE ItemId = @ItemId", new { ItemId = primaryId }, tx);

        foreach (var (display, norm) in normalizedTags)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO footage_tags (ItemId, TagName, NormalizedTag, CreatedUtc)
                VALUES (@ItemId, @TagName, @NormalizedTag, @CreatedUtc)
                ON CONFLICT(ItemId, NormalizedTag) DO UPDATE SET TagName = excluded.TagName
                """,
                new
                {
                    ItemId = primaryId,
                    TagName = display,
                    NormalizedTag = norm,
                    CreatedUtc = nowUtcStr
                },
                tx);
        }

        await tx.CommitAsync();
        return primaryId;
    }

    public async Task MarkFootageLabelCloudSyncedAsync(
        string itemId,
        DateTime syncedUpdatedUtc,
        int writtenCloudTagChunks)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;

        await using var conn = OpenConnection();
        var currentUpdatedRaw = await conn.QueryFirstOrDefaultAsync<string?>(
            "SELECT UpdatedUtc FROM footage_labels WHERE ItemId = @ItemId",
            new { ItemId = itemId });
        if (currentUpdatedRaw is null) return;

        DateTime currentUtc = TryParseIsoUtc(currentUpdatedRaw, out var parsed) ? parsed : DateTime.UnixEpoch;
        DateTime targetUtc = syncedUpdatedUtc.Kind == DateTimeKind.Utc
            ? syncedUpdatedUtc
            : syncedUpdatedUtc.ToUniversalTime();

        // Only clear PendingCloudSync if no newer local edit happened while the PATCH request was in flight
        bool stillCurrent = currentUtc <= targetUtc.AddMilliseconds(5);
        await conn.ExecuteAsync(
            """
            UPDATE footage_labels
            SET PendingCloudSync = CASE WHEN @ClearPending = 1 THEN 0 ELSE PendingCloudSync END,
                CloudTagChunks = @CloudTagChunks
            WHERE ItemId = @ItemId
            """,
            new
            {
                ItemId = itemId,
                ClearPending = stillCurrent ? 1 : 0,
                CloudTagChunks = Math.Max(0, writtenCloudTagChunks)
            });
    }

    public async Task<bool> ReconcileCloudLabelsBatchAsync(IEnumerable<CloudFileLabelMetadata> cloudFiles)
    {
        var list = cloudFiles
            .Where(c => !string.IsNullOrWhiteSpace(c.DriveFileId))
            .ToList();
        if (list.Count == 0) return false;

        bool anyLocalChange = false;

        await using var conn = OpenConnection();
        await using var tx = await conn.BeginTransactionAsync();

        foreach (var cloud in list)
        {
            var keys = new List<string>(3) { $"DRIVE::{cloud.DriveFileId.Trim()}" };
            if (!string.IsNullOrWhiteSpace(cloud.Md5Checksum))
            {
                keys.Add($"MD5::{cloud.Md5Checksum.Trim().ToLowerInvariant()}");
            }
            if (!string.IsNullOrWhiteSpace(cloud.Name) && cloud.SizeBytes >= 1024)
            {
                keys.Add($"SIG::{cloud.Name.Trim().ToLowerInvariant()}::{cloud.SizeBytes}");
            }

            string? matchedId = null;
            foreach (var key in keys.Where(k => !FootageLabelEngine.IsFallbackSignatureKey(k)))
            {
                matchedId = await conn.QueryFirstOrDefaultAsync<string?>(
                    "SELECT ItemId FROM footage_label_keys WHERE LookupKey = @Key COLLATE NOCASE",
                    new { Key = key },
                    tx);
                if (!string.IsNullOrWhiteSpace(matchedId)) break;
            }
            if (string.IsNullOrWhiteSpace(matchedId))
            {
                foreach (var key in keys.Where(FootageLabelEngine.IsFallbackSignatureKey))
                {
                    matchedId = await conn.QueryFirstOrDefaultAsync<string?>(
                        "SELECT ItemId FROM footage_label_keys WHERE LookupKey = @Key COLLATE NOCASE",
                        new { Key = key },
                        tx);
                    if (!string.IsNullOrWhiteSpace(matchedId)) break;
                }
            }

            if (!cloud.HasSkyVaultLabelState)
            {
                if (!string.IsNullOrWhiteSpace(matchedId))
                {
                    // Local label exists for this Drive file that hasn't been pushed to Drive properties yet
                    var localRow = await conn.QueryFirstOrDefaultAsync<(long IsFavorite, long TagCount)>(
                        """
                        SELECT fl.IsFavorite,
                               (SELECT COUNT(1) FROM footage_tags ft WHERE ft.ItemId = fl.ItemId) AS TagCount
                        FROM footage_labels fl
                        WHERE fl.ItemId = @ItemId
                        """,
                        new { ItemId = matchedId },
                        tx);

                    foreach (var key in keys)
                    {
                        await conn.ExecuteAsync(
                            """
                            INSERT INTO footage_label_keys (LookupKey, ItemId)
                            VALUES (@LookupKey, @ItemId)
                            ON CONFLICT(LookupKey) DO UPDATE SET ItemId = excluded.ItemId
                            """,
                            new { LookupKey = key, ItemId = matchedId },
                            tx);
                    }

                    if (localRow.IsFavorite != 0 || localRow.TagCount > 0)
                    {
                        await conn.ExecuteAsync(
                            "UPDATE footage_labels SET PendingCloudSync = 1 WHERE ItemId = @ItemId",
                            new { ItemId = matchedId },
                            tx);
                    }
                }
                continue;
            }

            DateTime cloudUtc = cloud.UpdatedUtc.Kind == DateTimeKind.Utc
                ? cloud.UpdatedUtc
                : cloud.UpdatedUtc.ToUniversalTime();
            string cloudUtcStr = cloudUtc.ToString("O");

            if (string.IsNullOrWhiteSpace(matchedId))
            {
                if (!cloud.IsFavorite && cloud.Tags.Count == 0)
                {
                    // Cleared cloud tombstone with no local record — nothing to materialize locally
                    continue;
                }

                string newId = Guid.NewGuid().ToString("N");
                await conn.ExecuteAsync(
                    """
                    INSERT INTO footage_labels (ItemId, IsFavorite, FavoritedUtc, UpdatedUtc, PendingCloudSync, CloudTagChunks)
                    VALUES (@ItemId, @IsFavorite, @FavoritedUtc, @UpdatedUtc, 0, @CloudTagChunks)
                    """,
                    new
                    {
                        ItemId = newId,
                        IsFavorite = cloud.IsFavorite ? 1 : 0,
                        FavoritedUtc = cloud.IsFavorite ? cloudUtcStr : null,
                        UpdatedUtc = cloudUtcStr,
                        CloudTagChunks = cloud.RawTagChunkCount
                    },
                    tx);

                foreach (var key in keys)
                {
                    await conn.ExecuteAsync(
                        """
                        INSERT INTO footage_label_keys (LookupKey, ItemId)
                        VALUES (@LookupKey, @ItemId)
                        ON CONFLICT(LookupKey) DO UPDATE SET ItemId = excluded.ItemId
                        """,
                        new { LookupKey = key, ItemId = newId },
                        tx);
                }

                foreach (var tag in cloud.Tags)
                {
                    string display = FootageLabelEngine.NormalizeTagDisplay(tag);
                    if (string.IsNullOrEmpty(display)) continue;
                    await conn.ExecuteAsync(
                        """
                        INSERT INTO footage_tags (ItemId, TagName, NormalizedTag, CreatedUtc)
                        VALUES (@ItemId, @TagName, @NormalizedTag, @CreatedUtc)
                        ON CONFLICT(ItemId, NormalizedTag) DO UPDATE SET TagName = excluded.TagName
                        """,
                        new
                        {
                            ItemId = newId,
                            TagName = display,
                            NormalizedTag = display.ToLowerInvariant(),
                            CreatedUtc = cloudUtcStr
                        },
                        tx);
                }

                anyLocalChange = true;
                continue;
            }

            // Both local record and cloud state exist — resolve via timestamp (Last-Write-Wins)
            var existing = await conn.QueryFirstOrDefaultAsync<(long IsFavorite, string UpdatedUtc, long CloudTagChunks)>(
                "SELECT IsFavorite, UpdatedUtc, CloudTagChunks FROM footage_labels WHERE ItemId = @ItemId",
                new { ItemId = matchedId },
                tx);

            foreach (var key in keys)
            {
                await conn.ExecuteAsync(
                    """
                    INSERT INTO footage_label_keys (LookupKey, ItemId)
                    VALUES (@LookupKey, @ItemId)
                    ON CONFLICT(LookupKey) DO UPDATE SET ItemId = excluded.ItemId
                    """,
                    new { LookupKey = key, ItemId = matchedId },
                    tx);
            }

            DateTime localUtc = TryParseIsoUtc(existing.UpdatedUtc, out var parsedLocal)
                ? parsedLocal
                : DateTime.UnixEpoch;
            long cloudMs = new DateTimeOffset(cloudUtc).ToUnixTimeMilliseconds();
            long localMs = new DateTimeOffset(localUtc).ToUnixTimeMilliseconds();

            if (cloudMs > localMs)
            {
                // Cloud is strictly newer (edited on another device) -> apply cloud state locally
                await conn.ExecuteAsync(
                    """
                    UPDATE footage_labels
                    SET IsFavorite = @IsFavorite,
                        FavoritedUtc = CASE
                            WHEN @IsFavorite = 1 AND FavoritedUtc IS NULL THEN @UpdatedUtc
                            WHEN @IsFavorite = 0 THEN NULL
                            ELSE FavoritedUtc
                        END,
                        UpdatedUtc = @UpdatedUtc,
                        PendingCloudSync = 0,
                        CloudTagChunks = @CloudTagChunks
                    WHERE ItemId = @ItemId
                    """,
                    new
                    {
                        ItemId = matchedId,
                        IsFavorite = cloud.IsFavorite ? 1 : 0,
                        UpdatedUtc = cloudUtcStr,
                        CloudTagChunks = cloud.RawTagChunkCount
                    },
                    tx);

                await conn.ExecuteAsync("DELETE FROM footage_tags WHERE ItemId = @ItemId", new { ItemId = matchedId }, tx);
                foreach (var tag in cloud.Tags)
                {
                    string display = FootageLabelEngine.NormalizeTagDisplay(tag);
                    if (string.IsNullOrEmpty(display)) continue;
                    await conn.ExecuteAsync(
                        """
                        INSERT INTO footage_tags (ItemId, TagName, NormalizedTag, CreatedUtc)
                        VALUES (@ItemId, @TagName, @NormalizedTag, @CreatedUtc)
                        ON CONFLICT(ItemId, NormalizedTag) DO UPDATE SET TagName = excluded.TagName
                        """,
                        new
                        {
                            ItemId = matchedId,
                            TagName = display,
                            NormalizedTag = display.ToLowerInvariant(),
                            CreatedUtc = cloudUtcStr
                        },
                        tx);
                }

                anyLocalChange = true;
            }
            else if (localMs > cloudMs)
            {
                // Local is strictly newer (edited offline here) -> keep local and queue push to Drive
                await conn.ExecuteAsync(
                    """
                    UPDATE footage_labels
                    SET PendingCloudSync = 1,
                        CloudTagChunks = MAX(CloudTagChunks, @CloudTagChunks)
                    WHERE ItemId = @ItemId
                    """,
                    new
                    {
                        ItemId = matchedId,
                        CloudTagChunks = cloud.RawTagChunkCount
                    },
                    tx);
            }
            else
            {
                await conn.ExecuteAsync(
                    """
                    UPDATE footage_labels
                    SET PendingCloudSync = 0,
                        CloudTagChunks = @CloudTagChunks
                    WHERE ItemId = @ItemId
                    """,
                    new
                    {
                        ItemId = matchedId,
                        CloudTagChunks = cloud.RawTagChunkCount
                    },
                    tx);
            }
        }

        await tx.CommitAsync();
        return anyLocalChange;
    }

    public async Task<List<PendingCloudLabelPush>> GetPendingCloudLabelPushesAsync(string? accountIdFilter = null)
    {
        await using var conn = OpenConnection();

        var pendingLabels = (await conn.QueryAsync<(string ItemId, long IsFavorite, string UpdatedUtc, long CloudTagChunks)>(
                "SELECT ItemId, IsFavorite, UpdatedUtc, CloudTagChunks FROM footage_labels WHERE PendingCloudSync = 1"))
            .ToList();

        if (pendingLabels.Count == 0)
        {
            return [];
        }

        var itemIds = pendingLabels.Select(p => p.ItemId).ToList();
        var keys = (await conn.QueryAsync<(string LookupKey, string ItemId)>(
                "SELECT LookupKey, ItemId FROM footage_label_keys WHERE ItemId IN @Ids",
                new { Ids = itemIds }))
            .GroupBy(k => k.ItemId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => x.LookupKey).ToList(), StringComparer.Ordinal);

        var tagsByItem = (await conn.QueryAsync<(string ItemId, string TagName)>(
                "SELECT ItemId, TagName FROM footage_tags WHERE ItemId IN @Ids ORDER BY CreatedUtc ASC, TagName ASC",
                new { Ids = itemIds }))
            .GroupBy(t => t.ItemId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => x.TagName).ToList(), StringComparer.Ordinal);

        string cloudSql = string.IsNullOrWhiteSpace(accountIdFilter)
            ? "SELECT DriveFileId, AccountId, Name, Md5Checksum FROM cloud_files WHERE IsTrashed = 0"
            : "SELECT DriveFileId, AccountId, Name, Md5Checksum FROM cloud_files WHERE IsTrashed = 0 AND AccountId = @AccountId";

        var cloudRows = (await conn.QueryAsync<(string DriveFileId, string AccountId, string Name, string Md5Checksum)>(
                cloudSql,
                new { AccountId = accountIdFilter }))
            .ToList();

        var cloudByDriveId = new Dictionary<string, (string DriveFileId, string AccountId, string Name)>(StringComparer.Ordinal);
        var cloudByMd5 = new Dictionary<string, (string DriveFileId, string AccountId, string Name)>(StringComparer.OrdinalIgnoreCase);

        foreach (var cf in cloudRows)
        {
            if (string.IsNullOrWhiteSpace(cf.DriveFileId) || !CloudStreamService.IsRealGoogleDriveFileId(cf.DriveFileId))
            {
                continue;
            }
            cloudByDriveId[cf.DriveFileId] = (cf.DriveFileId, cf.AccountId, cf.Name);
            if (!string.IsNullOrWhiteSpace(cf.Md5Checksum) && !cloudByMd5.ContainsKey(cf.Md5Checksum))
            {
                cloudByMd5[cf.Md5Checksum] = (cf.DriveFileId, cf.AccountId, cf.Name);
            }
        }

        var pushes = new List<PendingCloudLabelPush>();
        foreach (var row in pendingLabels)
        {
            if (!keys.TryGetValue(row.ItemId, out var itemKeys)) continue;

            (string DriveFileId, string AccountId, string Name)? targetCloud = null;
            foreach (var k in itemKeys)
            {
                if (k.StartsWith("DRIVE::", StringComparison.OrdinalIgnoreCase))
                {
                    string id = k["DRIVE::".Length..];
                    if (cloudByDriveId.TryGetValue(id, out var matched))
                    {
                        targetCloud = matched;
                        break;
                    }
                }
            }

            if (targetCloud is null)
            {
                foreach (var k in itemKeys)
                {
                    if (k.StartsWith("MD5::", StringComparison.OrdinalIgnoreCase))
                    {
                        string md5 = k["MD5::".Length..];
                        if (cloudByMd5.TryGetValue(md5, out var matched))
                        {
                            targetCloud = matched;
                            break;
                        }
                    }
                }
            }

            if (targetCloud is null) continue;

            pushes.Add(new PendingCloudLabelPush
            {
                ItemId = row.ItemId,
                DriveFileId = targetCloud.Value.DriveFileId,
                AccountId = targetCloud.Value.AccountId,
                FileName = targetCloud.Value.Name,
                IsFavorite = row.IsFavorite != 0,
                Tags = tagsByItem.TryGetValue(row.ItemId, out var tList) ? tList : [],
                UpdatedUtc = TryParseIsoUtc(row.UpdatedUtc, out var dt) ? dt : DateTime.UtcNow,
                PreviousCloudTagChunks = (int)Math.Max(0, row.CloudTagChunks)
            });
        }

        return pushes;
    }

    public async Task LinkFootageLabelKeysBatchAsync(IEnumerable<(string LookupKey, string ItemId)> links)
    {
        var list = links
            .Where(l => !string.IsNullOrWhiteSpace(l.LookupKey) && !string.IsNullOrWhiteSpace(l.ItemId))
            .GroupBy(l => l.LookupKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .ToList();

        if (list.Count == 0) return;

        await using var conn = OpenConnection();
        await using var tx = await conn.BeginTransactionAsync();

        foreach (var (lookupKey, itemId) in list)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO footage_label_keys (LookupKey, ItemId)
                VALUES (@LookupKey, @ItemId)
                ON CONFLICT(LookupKey) DO UPDATE SET ItemId = excluded.ItemId
                """,
                new { LookupKey = lookupKey, ItemId = itemId },
                tx);
        }

        await tx.CommitAsync();
    }
}
