using Dapper;
using Microsoft.Data.Sqlite;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.Core.Data;

public sealed partial class SkyVaultDatabase
{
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

    public async Task UpdateCloudFileThumbnailPathAsync(string driveFileId, string thumbnailCachePath)
    {
        await using var conn = OpenConnection();
        await conn.ExecuteAsync(
            "UPDATE cloud_files SET ThumbnailCachePath = @Path WHERE DriveFileId = @Id",
            new { Path = thumbnailCachePath, Id = driveFileId });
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
}
