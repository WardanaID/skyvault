using System.Globalization;
using Dapper;
using Microsoft.Data.Sqlite;
using SkyVault.Core.Services;

namespace SkyVault.Core.Data;

public sealed partial class SkyVaultDatabase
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

            CREATE TABLE IF NOT EXISTS local_media_cache (
                VolumeId TEXT NOT NULL,
                RelativePath TEXT NOT NULL,
                SizeBytes INTEGER NOT NULL,
                LastWriteUtcTicks INTEGER NOT NULL,
                Width INTEGER NOT NULL DEFAULT 0,
                Height INTEGER NOT NULL DEFAULT 0,
                DurationMs INTEGER NOT NULL DEFAULT 0,
                ThumbnailPath TEXT,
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
}
