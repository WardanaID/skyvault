using Dapper;
using SkyVault.Core.Models;

namespace SkyVault.Core.Data;

public sealed partial class SkyVaultDatabase
{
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
}
